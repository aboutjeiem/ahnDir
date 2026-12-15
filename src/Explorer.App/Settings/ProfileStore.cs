using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Explorer.App.Settings;

/// <summary>One profile: an id that names its folder, and the name the user gave it.</summary>
public sealed class ProfileInfo
{
    public string Id { get; set; } = ProfileStore.DefaultId;
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// Profiles, Chrome-style: each one a folder of its own settings -- open tabs and layout,
/// bookmarks, saved searches, backup profiles, shortcuts, history -- run in a window of its
/// own, so several can be open at once.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout.</b> The default profile is the data folder the app has always used
/// (<c>%LOCALAPPDATA%\ahnDir</c>, or <c>EXPLORER_DATA_DIR</c>), so a user who never makes a
/// profile sees nothing change. Every other profile is <c>Profiles\&lt;id&gt;</c> under it,
/// and <c>profiles.json</c> beside them holds the names. What belongs to the machine
/// rather than to a person -- the drive index -- stays in the root, shared.
/// </para>
/// <para>
/// <b>One process per profile.</b> A profile is chosen once, at startup
/// (<c>--profile &lt;id&gt;</c>), and a named mutex keeps a second window off the same
/// profile: two processes saving one settings file would each overwrite the other's tabs
/// on close. A second launch brings the first window forward instead.
/// </para>
/// </remarks>
public static class ProfileStore
{
    public const string DefaultId = "default";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>The profile this process runs, chosen at startup.</summary>
    public static string Current { get; private set; } = DefaultId;

    /// <summary>The app's data folder: the default profile's, and the parent of every other.</summary>
    public static string RootDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable("EXPLORER_DATA_DIR");
            return !string.IsNullOrWhiteSpace(overrideDir)
                ? overrideDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ahnDir");
        }
    }

    public static string RegistryFile => Path.Combine(RootDirectory, "profiles.json");

    /// <summary>The folder holding a profile's settings and history.</summary>
    public static string DirectoryOf(string id) =>
        id == DefaultId ? RootDirectory : Path.Combine(RootDirectory, "Profiles", id);

    /// <summary>Makes <paramref name="id"/> the profile this process runs. Unknown ids fall back to the default.</summary>
    public static void Use(string? id) =>
        Current = id is not null && id != DefaultId && Find(id) is not null ? id : DefaultId;

    /// <summary>The <c>--profile</c> value on a command line, or null.</summary>
    public static string? ParseArgument(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--profile", StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }

        return null;
    }

    // ---------------------------------------------------------------- the list

    /// <summary>Every profile, the default first. The default's name falls back to the given word.</summary>
    public static List<ProfileInfo> List(string defaultName = "Default")
    {
        var saved = Read();
        var list = new List<ProfileInfo>
        {
            saved.FirstOrDefault(p => p.Id == DefaultId) ?? new ProfileInfo { Id = DefaultId, Name = defaultName },
        };
        if (string.IsNullOrWhiteSpace(list[0].Name)) list[0].Name = defaultName;

        list.AddRange(saved.Where(p => p.Id != DefaultId && Directory.Exists(DirectoryOf(p.Id))));
        return list;
    }

    public static ProfileInfo? Find(string id) =>
        id == DefaultId ? List()[0] : Read().FirstOrDefault(p => p.Id == id && Directory.Exists(DirectoryOf(p.Id)));

    /// <summary>
    /// Makes a profile named <paramref name="name"/>. With <paramref name="copyFrom"/> it
    /// starts as that profile does -- its settings file copied, tabs and all -- which is the
    /// "branch off" a user asks for; without it, it starts empty.
    /// </summary>
    public static ProfileInfo Create(string name, string? copyFrom)
    {
        var profile = new ProfileInfo
        {
            Id = NewId(),
            Name = string.IsNullOrWhiteSpace(name) ? "Profile" : name.Trim(),
            CreatedUtc = DateTime.UtcNow,
        };

        string folder = DirectoryOf(profile.Id);
        Directory.CreateDirectory(folder);

        if (copyFrom is not null)
        {
            string source = Path.Combine(DirectoryOf(copyFrom), "settings.json");
            if (File.Exists(source)) File.Copy(source, Path.Combine(folder, "settings.json"), overwrite: true);
        }

        var all = Read();
        all.Add(profile);
        Write(all);
        return profile;
    }

    public static void Rename(string id, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        var all = Read();
        var profile = all.FirstOrDefault(p => p.Id == id);
        if (profile is null)
        {
            // The default is listed before it has ever been named.
            profile = new ProfileInfo { Id = id, CreatedUtc = DateTime.UtcNow };
            all.Insert(0, profile);
        }

        profile.Name = name.Trim();
        Write(all);
    }

    /// <summary>
    /// Takes a profile off the list. Its folder is the caller's to dispose of -- the app
    /// sends it to the Recycle Bin through the shell -- and the default cannot be removed.
    /// </summary>
    public static bool Remove(string id)
    {
        if (id == DefaultId) return false;

        var all = Read();
        int removed = all.RemoveAll(p => p.Id == id);
        if (removed > 0) Write(all);
        return removed > 0;
    }

    private static string NewId() => "p" + Guid.NewGuid().ToString("N")[..8];

    private static List<ProfileInfo> Read()
    {
        try
        {
            if (!File.Exists(RegistryFile)) return [];
            return JsonSerializer.Deserialize<List<ProfileInfo>>(File.ReadAllText(RegistryFile), Options) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void Write(List<ProfileInfo> profiles)
    {
        Directory.CreateDirectory(RootDirectory);
        string temp = RegistryFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(profiles, Options));
        File.Move(temp, RegistryFile, overwrite: true);
    }

    // ---------------------------------------------------------------- one window per profile

    /// <summary>
    /// Claims a profile for this process; null when another process has it. Named after the
    /// data folder as well as the profile, so a test run in a scratch folder never collides
    /// with the user's own windows.
    /// </summary>
    public static Mutex? Claim(string id)
    {
        string root = RootDirectory.ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..12];
        var mutex = new Mutex(initiallyOwned: true, $@"Local\ahnDir.profile.{hash}.{id}", out bool created);
        if (created) return mutex;

        mutex.Dispose();
        return null;
    }
}
