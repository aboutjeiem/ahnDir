using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Explorer.App.Mvvm;
using Explorer.App.Settings;
using Explorer.Core.Model;
using Explorer.Core.Search;
using Explorer.Shell;

namespace Explorer.App.Search;

/// <summary>Which column the results are ordered by.</summary>
public enum SearchSortKey { Name, Folder, Size, Modified }

/// <summary>Where the rows on screen came from.</summary>
public enum SearchEngine { None, Everything, Index }

/// <summary>
/// The search window's state: the query, the rows, and which engine produced them.
/// </summary>
/// <remarks>
/// <para>
/// Everything is asked first, since it is instant and understands its own syntax. When
/// it is not running (or does not answer), the app's own index of every fixed drive
/// answers instead (<see cref="FileIndexService"/>). While that index is still being
/// built the rows are what it has read so far, the status line says so, and the search
/// runs again as the build makes progress.
/// </para>
/// <para>
/// Typing is coalesced by a timer that stops once it fires: nothing is armed while the
/// user is not typing. The wait is as long as the engine needs and no longer -- see
/// <see cref="Pace"/> -- and 1 s of typing searches anyway. Each run cancels the one
/// before it, and the rows are replaced wholesale, never patched.
/// </para>
/// </remarks>
public sealed class SearchViewModel : ObservableObject, IDisposable
{
    /// <summary>Rows kept per search. A list this long is already past reading.</summary>
    public const int MaxResults = 2000;

    /// <summary>The wait after a search that took a while: the app's usual coalescing.</summary>
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(150);

    /// <summary>The wait after a search that came back at once.</summary>
    private static readonly TimeSpan Brisk = TimeSpan.FromMilliseconds(30);

    /// <summary>What counts as at once.</summary>
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(60);

    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(1);

    private readonly FileIndexService? _index;
    private readonly Func<bool> _includeHidden;
    private readonly EverythingConnection? _everything;
    private readonly DispatcherTimer _debounce;
    private readonly Stopwatch _sinceFirstKey = new();

    private CancellationTokenSource? _run;
    private string _query = string.Empty;
    private IReadOnlyList<FsEntry> _results = [];
    private string _statusText = string.Empty;
    private bool _isSearching;
    private SearchEngine _engine;
    private int _total;
    private SearchSortKey _sortKey = SearchSortKey.Name;
    private bool _descending;

    /// <param name="index">The app's own index, used when Everything does not answer.</param>
    /// <param name="includeHidden">Whether the index lists hidden and system items.</param>
    /// <param name="everything">Null to never ask Everything (used by the self-test).</param>
    public SearchViewModel(FileIndexService? index, Func<bool> includeHidden, EverythingConnection? everything)
    {
        _index = index;
        _includeHidden = includeHidden;
        _everything = everything;

        if (_index is not null)
        {
            _index.Changed += OnIndexChanged;
            _index.Rebuilt += OnIndexRebuilt;
        }

        // Brisk until a search says otherwise: both engines answer in milliseconds, and
        // the first keystroke should not be the slowest.
        _debounce = new DispatcherTimer { Interval = Brisk };
        _debounce.Tick += (_, _) => Flush();

        _statusText = Loc.Text("S_Search_Prompt");
        Loc.Changed += OnLanguageChanged;
    }

    public string Query
    {
        get => _query;
        set
        {
            value ??= string.Empty;
            if (!SetProperty(ref _query, value)) return;

            if (!_sinceFirstKey.IsRunning) _sinceFirstKey.Restart();
            _debounce.Stop();

            if (_sinceFirstKey.Elapsed >= Cap) Flush();
            else _debounce.Start();
        }
    }

    /// <summary>The rows, replaced as a whole on every search.</summary>
    public IReadOnlyList<FsEntry> Results
    {
        get => _results;
        private set => SetProperty(ref _results, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set => SetProperty(ref _isSearching, value);
    }

    public SearchEngine Engine
    {
        get => _engine;
        private set => SetProperty(ref _engine, value);
    }

    /// <summary>How many matched in all, of which <see cref="Results"/> holds the first.</summary>
    public int Total => _total;

    public SearchSortKey SortKey => _sortKey;
    public bool SortDescending => _descending;

    /// <summary>
    /// Searches pinned beneath the query, oldest first. The query searches within all of
    /// them: every pin must hold as well as the query.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<string> Pinned { get; } = new();

    /// <summary>True when a pin or the query has something to search for.</summary>
    public bool HasSearch => Pinned.Count > 0 || _query.Trim().Length > 0;

    /// <summary>
    /// Pins the query in the box: the box empties, and what is typed next searches within
    /// its results. Nothing to pin, nothing happens.
    /// </summary>
    public bool PinQuery()
    {
        string text = _query.Trim();
        if (text.Length == 0) return false;

        Pinned.Add(text);
        _query = string.Empty;
        OnPropertyChanged(nameof(Query));
        RunNow();
        return true;
    }

    /// <summary>Takes a pin away; the results widen to what is left.</summary>
    public void Unpin(int index)
    {
        if (index < 0 || index >= Pinned.Count) return;
        Pinned.RemoveAt(index);
        RunNow();
    }

    /// <summary>Replaces the pins and the query at once, then searches (a saved search).</summary>
    public void Load(IReadOnlyList<string> pinned, string query)
    {
        Pinned.Clear();
        foreach (string pin in pinned) Pinned.Add(pin);
        _query = query;
        OnPropertyChanged(nameof(Query));
        RunNow();
    }

    /// <summary>
    /// The pins and the query as one Everything query. Everything groups with angle
    /// brackets, so each part keeps its own ORs: <c>&lt;a | b&gt; &lt;c&gt;</c>.
    /// </summary>
    public static string ForEverything(IReadOnlyList<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(" ", parts.Select(part => "<" + part + ">"));

    /// <summary>Completes when the latest search has published its rows.</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>Clicking the same column again reverses it, as in the panels.</summary>
    public void SortBy(SearchSortKey key)
    {
        if (_sortKey == key) _descending = !_descending;
        else
        {
            _sortKey = key;
            _descending = key is SearchSortKey.Size or SearchSortKey.Modified;
        }

        OnPropertyChanged(nameof(SortKey));
        OnPropertyChanged(nameof(SortDescending));
        RunNow();
    }

    /// <summary>Runs the search for the current text at once, skipping the quiet period.</summary>
    public void RunNow()
    {
        _debounce.Stop();
        _sinceFirstKey.Reset();
        Completion = RunAsync();
    }

    private void Flush()
    {
        _debounce.Stop();
        _sinceFirstKey.Reset();
        Completion = RunAsync();
    }

    private async Task RunAsync()
    {
        _run?.Cancel();
        var run = new CancellationTokenSource();
        _run = run;

        var parts = Pinned.Append(_query.Trim()).Where(part => part.Length > 0).ToList();
        if (parts.Count == 0)
        {
            Publish([], 0, SearchEngine.None, Loc.Text("S_Search_Prompt"));
            return;
        }

        IsSearching = true;
        StatusText = Loc.Text("S_Search_Searching");
        var clock = Stopwatch.StartNew();

        if (_everything is not null)
        {
            var answer = await _everything.QueryAsync(ForEverything(parts), MaxResults, ToEverythingSort(), run.Token);
            if (run.IsCancellationRequested) return;

            if (answer is not null)
            {
                var rows = new List<FsEntry>(answer.Items.Count);
                foreach (var item in answer.Items) rows.Add(ToEntry(item));

                Pace(clock.Elapsed);
                Publish(rows, answer.Total, SearchEngine.Everything,
                    Loc.Format("S_Search_StatusEverything",
                        rows.Count.ToString("N0"), answer.Total.ToString("N0"), clock.ElapsedMilliseconds));
                return;
            }
        }

        if (_index is null)
        {
            Publish([], 0, SearchEngine.None, Loc.Text("S_Search_NoIndex"));
            return;
        }

        _index.EnsureStarted();
        var index = _index.Index;

        // Only a first build is worth saying anything about; a walk checking a loaded
        // cache is not, and its rows are not the partial kind that are re-searched as it
        // reads.
        bool building = _index.IsPartial;
        bool hidden = _includeHidden();
        var key = ToIndexSort(_sortKey);
        bool descending = _descending;

        IndexSearchResult found;
        try
        {
            var parsed = SearchQuery.All(parts);
            found = await Task.Run(() => index.Search(parsed, MaxResults, hidden, key, descending, run.Token), run.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // Say so rather than leave "Searching..." on screen for good.
            if (!run.IsCancellationRequested)
                Publish([], 0, SearchEngine.Index, Loc.Format("S_Search_Failed", ex.Message));
            return;
        }

        if (run.IsCancellationRequested) return;

        var entries = new List<FsEntry>(found.Items.Count);
        foreach (var hit in found.Items) entries.Add(ToEntry(hit));

        _fromPartialIndex = building;
        Pace(clock.Elapsed);
        string count = entries.Count.ToString("N0"), total = found.Total.ToString("N0");
        string items = index.Count.ToString("N0");
        Publish(entries, found.Total, SearchEngine.Index, building
            ? Loc.Format("S_Search_StatusIndexing", count, total, items, clock.ElapsedMilliseconds)
            : Loc.Format("S_Search_StatusIndex", count, total, items, clock.ElapsedMilliseconds));
    }

    /// <summary>
    /// How long the next keystroke waits before searching, from how long this search took.
    /// </summary>
    /// <remarks>
    /// The wait is dead time the user feels, and it was set to the 150 ms the rest of the
    /// app coalesces bursts of OS messages on -- which is the wrong measure here, because
    /// there is no burst: Everything answers in about a millisecond and our own index in
    /// tens, so almost all of the wait was the wait. A search that came back at once earns
    /// the short wait, and one that did not (a loose query over millions of rows, a build
    /// still reading) goes back to the long one, so typing cannot queue one scan behind
    /// another.
    /// </remarks>
    private void Pace(TimeSpan took) => _debounce.Interval = took <= Quick ? Brisk : Quiet;

    /// <summary>The wait the next keystroke would take, for the self-test.</summary>
    internal TimeSpan WaitBeforeSearching => _debounce.Interval;

    /// <summary>
    /// Takes rows that are gone from the disk off the list: the paths given, and anything
    /// under one of them (a deleted folder takes its contents with it).
    /// </summary>
    /// <remarks>
    /// Not a new search. Neither engine has heard of the delete yet when it finishes --
    /// Everything and the index both learn of it from the file system a moment later -- so
    /// asking again at once would bring the deleted rows straight back. The list is still
    /// replaced as a whole, as every search replaces it.
    /// </remarks>
    public void Forget(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0 || _results.Count == 0) return;

        var gone = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var under = paths.Select(path => path.TrimEnd('\\') + "\\").ToList();

        var kept = new List<FsEntry>(_results.Count);
        foreach (var row in _results)
        {
            string full = row.FullPath;
            if (gone.Contains(full)) continue;
            if (under.Any(prefix => full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
            kept.Add(row);
        }

        int removed = _results.Count - kept.Count;
        if (removed == 0) return;

        _total = Math.Max(kept.Count, _total - removed);
        Results = kept;
        OnPropertyChanged(nameof(Total));
    }

    private void Publish(IReadOnlyList<FsEntry> rows, int total, SearchEngine engine, string status)
    {
        _total = total;
        Engine = engine;
        Results = rows;
        StatusText = status;
        IsSearching = false;
        OnPropertyChanged(nameof(Total));
    }

    private EverythingSort ToEverythingSort() => (_sortKey, _descending) switch
    {
        (SearchSortKey.Folder, false) => EverythingSort.PathAscending,
        (SearchSortKey.Folder, true) => EverythingSort.PathDescending,
        (SearchSortKey.Size, false) => EverythingSort.SizeAscending,
        (SearchSortKey.Size, true) => EverythingSort.SizeDescending,
        (SearchSortKey.Modified, false) => EverythingSort.DateModifiedAscending,
        (SearchSortKey.Modified, true) => EverythingSort.DateModifiedDescending,
        (_, true) => EverythingSort.NameDescending,
        _ => EverythingSort.NameAscending,
    };

    private static IndexSortKey ToIndexSort(SearchSortKey key) => key switch
    {
        SearchSortKey.Folder => IndexSortKey.Folder,
        SearchSortKey.Size => IndexSortKey.Size,
        SearchSortKey.Modified => IndexSortKey.Modified,
        _ => IndexSortKey.Name,
    };

    /// <summary>An index row as the row type the panels and icons already know.</summary>
    public static FsEntry ToEntry(IndexHit hit) => new(
        hit.Name, hit.Directory, hit.IsDirectory, hit.IsDirectory ? 0 : hit.Size,
        hit.ModifiedUtc, hit.ModifiedUtc, hit.Attributes);

    /// <summary>True while the rows on screen came from an index that was still being built.</summary>
    private bool _fromPartialIndex;

    /// <summary>
    /// The index grew: ask again, but only while the rows on screen came from a build that
    /// was still running, so they fill in as the drives are read and once more when it
    /// finishes.
    /// </summary>
    /// <remarks>
    /// Not for the watcher's changes once the index is complete. Something on the disk
    /// changes every second or so (logs, caches, the browser), and redrawing the whole list
    /// that often kept a core busy while nobody touched anything. A finished index answers
    /// the next keystroke with what is on disk then.
    /// </remarks>
    private void OnIndexChanged()
    {
        _debounce.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_fromPartialIndex) return;
            if (_engine != SearchEngine.Index || !HasSearch) return;
            RunNow();
        });
    }

    /// <summary>
    /// A walk of the drives finished: ask once more, since the rows on screen came from
    /// the index as it was before. Once, not on every tick of the walk -- the whole point
    /// of telling this apart from <see cref="OnIndexChanged"/>.
    /// </summary>
    private void OnIndexRebuilt()
    {
        _debounce.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _engine != SearchEngine.Index || !HasSearch) return;
            RunNow();
        });
    }

    /// <summary>An Everything row as the row type the panels and icons already know.</summary>
    public static FsEntry ToEntry(EverythingItem item) => new(
        item.Name,
        item.Directory,
        item.IsFolder,
        item.IsFolder ? 0 : item.Size,
        item.ModifiedUtc,
        item.ModifiedUtc,
        item.IsFolder ? FileAttributes.Directory : FileAttributes.Normal);

    private void OnLanguageChanged()
    {
        if (!HasSearch) StatusText = Loc.Text("S_Search_Prompt");
        else RunNow();
    }

    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        if (_index is not null)
        {
            _index.Changed -= OnIndexChanged;
            _index.Rebuilt -= OnIndexRebuilt;
        }

        _debounce.Stop();
        _run?.Cancel();
        _everything?.Dispose();
        Loc.Changed -= OnLanguageChanged;
    }
}
