using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace Explorer.App.Operations;

/// <summary>
/// Reads and writes the shell's file clipboard format.
/// </summary>
/// <remarks>
/// <para>
/// Two formats together make a cut or copy work across applications:
/// <c>CF_HDROP</c> (<c>DataFormats.FileDrop</c>) carries the paths, and
/// <c>CFSTR_PREFERREDDROPEFFECT</c> carries the intent. Without the second one every
/// paste looks like a copy, so "cut" in File Explorer followed by paste here would
/// duplicate the file instead of moving it -- and our own cut would behave the same way
/// in Explorer.
/// </para>
/// <para>
/// All of this must run on the STA UI thread, which is where the view models live.
/// The clipboard is also a shared system resource that another process can hold open, so
/// every access retries rather than throwing at the user.
/// </para>
/// </remarks>
public static class FileClipboard
{
    private const string PreferredDropEffect = "Preferred DropEffect";

    private const int DropEffectCopy = 1;
    private const int DropEffectMove = 2;

    private const int RetryCount = 5;
    private const int RetryDelayMs = 40;

    /// <summary>Puts paths on the clipboard, marked as a copy or a move.</summary>
    public static bool SetFiles(IReadOnlyList<string> paths, bool move)
    {
        if (paths.Count == 0) return false;

        var data = new DataObject();

        var collection = new StringCollection();
        foreach (string path in paths) collection.Add(path);
        data.SetFileDropList(collection);

        // The drop effect is a single little-endian DWORD in a memory stream.
        var stream = new MemoryStream(4);
        stream.Write(BitConverter.GetBytes(move ? DropEffectMove : DropEffectCopy));
        stream.Position = 0;
        data.SetData(PreferredDropEffect, stream);

        return Retry(() => Clipboard.SetDataObject(data, copy: true));
    }

    /// <summary>
    /// Reads file paths from the clipboard. <paramref name="move"/> is true when the
    /// source marked them as cut.
    /// </summary>
    public static bool TryGetFiles(out IReadOnlyList<string> paths, out bool move)
    {
        paths = [];
        move = false;

        IDataObject? data = null;
        if (!Retry(() => data = Clipboard.GetDataObject()) || data is null) return false;

        try
        {
            if (!data.GetDataPresent(DataFormats.FileDrop)) return false;
            if (data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return false;

            paths = files;
            move = ReadMoveFlag(data);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Puts plain text on the clipboard, with the same retry as the file formats.
    /// </summary>
    public static bool SetText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;

        return Retry(() => Clipboard.SetText(text));
    }

    /// <summary>True when the clipboard currently holds files we could paste.</summary>
    public static bool ContainsFiles()
    {
        IDataObject? data = null;
        if (!Retry(() => data = Clipboard.GetDataObject()) || data is null) return false;

        try
        {
            return data.GetDataPresent(DataFormats.FileDrop);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Clears the clipboard after a cut has been consumed, so a second paste cannot try
    /// to move files that are no longer where the clipboard says they are.
    /// </summary>
    public static void Clear() => Retry(Clipboard.Clear);

    private static bool ReadMoveFlag(IDataObject data)
    {
        try
        {
            if (!data.GetDataPresent(PreferredDropEffect)) return false;
            if (data.GetData(PreferredDropEffect) is not MemoryStream stream) return false;

            Span<byte> buffer = stackalloc byte[4];
            stream.Position = 0;
            if (stream.Read(buffer) != 4) return false;

            // The source may combine effects (for example copy|move); move wins, because
            // that is what Explorer sets for a cut.
            int effect = BitConverter.ToInt32(buffer);
            return (effect & DropEffectMove) != 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Retries a clipboard access a few times.
    /// </summary>
    /// <remarks>
    /// The clipboard is opened exclusively by whoever touches it, so a background process
    /// (a clipboard manager, another editor) routinely makes the first attempt throw
    /// <c>COMException</c>/<c>ExternalException</c>. Retrying briefly is the normal fix;
    /// surfacing the exception would mean Ctrl+C randomly failing.
    /// </remarks>
    private static bool Retry(Action action)
    {
        for (int attempt = 0; attempt < RetryCount; attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception)
            {
                if (attempt == RetryCount - 1) return false;
                Thread.Sleep(RetryDelayMs);
            }
        }

        return false;
    }
}
