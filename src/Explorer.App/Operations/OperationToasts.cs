using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using Explorer.App.Mvvm;
using Explorer.App.Settings;
using Explorer.Shell.Interop;

namespace Explorer.App.Operations;

public enum ToastState { Running, Succeeded, Failed, Aborted }

/// <summary>
/// One file operation as the toast under the history button shows it: running with a
/// progress bar, then its result for a few seconds.
/// </summary>
public sealed class OperationToast : ObservableObject
{
    private readonly FileOperationRequest _request;
    private ToastState _state = ToastState.Running;
    private double _fraction;
    private bool _isIndeterminate = true;
    private string _detail;
    private string? _error;

    internal OperationToast(FileOperationRequest request)
    {
        _request = request;
        _detail = Loc.Text("S_Toast_Starting");
    }

    public FileOperationKind Kind => _request.Kind;

    public ToastState State
    {
        get => _state;
        private set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(Glyph));
            OnPropertyChanged(nameof(GlyphBrushKey));
        }
    }

    public bool IsRunning => _state == ToastState.Running;

    /// <summary>"Copying · report.txt and 2 more", then "Copied · ..." or "Copy failed".</summary>
    public string Title
    {
        get
        {
            string verb = (_state, Kind) switch
            {
                (ToastState.Running, FileOperationKind.Copy) => "S_Toast_Copying",
                (ToastState.Running, FileOperationKind.Move) => "S_Toast_Moving",
                (ToastState.Running, FileOperationKind.Rename) => "S_Toast_Renaming",
                (ToastState.Running, _) => "S_Toast_Deleting",
                (ToastState.Succeeded, FileOperationKind.Copy) => "S_Toast_Copied",
                (ToastState.Succeeded, FileOperationKind.Move) => "S_Toast_Moved",
                (ToastState.Succeeded, FileOperationKind.Rename) => "S_Toast_Renamed",
                (ToastState.Succeeded, _) => "S_Toast_Deleted",
                (ToastState.Aborted, _) => "S_Toast_Aborted",
                _ => "S_Toast_Failed",
            };

            // A failure or a cancel names the operation: "Move failed", not just "Failed".
            string head = _state is ToastState.Failed or ToastState.Aborted
                ? Loc.Format(verb, Loc.Text(Kind switch
                {
                    FileOperationKind.Copy => "S_History_Kind_Copy",
                    FileOperationKind.Move => "S_History_Kind_Move",
                    FileOperationKind.Rename => "S_History_Kind_Rename",
                    _ => "S_History_Kind_Delete",
                }))
                : Loc.Text(verb);

            return head + "  ·  " + Items;
        }
    }

    /// <summary>Where it goes: the destination, the Recycle Bin, or nowhere at all.</summary>
    public string Subtitle => Kind switch
    {
        FileOperationKind.Copy or FileOperationKind.Move => Loc.Format("S_Toast_To", _request.DestinationFolder ?? string.Empty),
        FileOperationKind.Rename => Loc.Format("S_Toast_InFolder",
            _request.Sources.Count > 0 ? Path.GetDirectoryName(_request.Sources[0]) ?? string.Empty : string.Empty),
        FileOperationKind.Delete when _request.PermanentDelete => Loc.Text("S_Toast_Permanently"),
        _ => Loc.Text("S_Toast_ToRecycleBin"),
    };

    private string Items
    {
        get
        {
            var sources = _request.Sources;
            if (sources.Count == 0) return string.Empty;

            string first = Path.GetFileName(sources[0].TrimEnd('\\'));
            if (first.Length == 0) first = sources[0];
            return sources.Count == 1 ? first : Loc.Format("S_History_MoreItems", first, sources.Count - 1);
        }
    }

    public double Fraction
    {
        get => _fraction;
        private set => SetProperty(ref _fraction, value);
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set => SetProperty(ref _isIndeterminate, value);
    }

    /// <summary>While running, the percentage and the current item; after, the result.</summary>
    public string Detail
    {
        get => _detail;
        private set => SetProperty(ref _detail, value);
    }

    public string Glyph => _state switch
    {
        ToastState.Succeeded => "",
        ToastState.Failed => "",
        ToastState.Aborted => "",
        _ => Kind switch
        {
            FileOperationKind.Copy => "",
            FileOperationKind.Move => "",
            FileOperationKind.Rename => "",
            _ => "",
        },
    };

    public string GlyphBrushKey => _state switch
    {
        ToastState.Succeeded => "SuccessBrush",
        ToastState.Failed => "ErrorBrush",
        ToastState.Aborted => "WarningBrush",
        _ => "AccentBrush",
    };

    /// <summary>Items done in the last report: with nothing sized, the only count there is.</summary>
    public int ItemsDone { get; private set; }

    internal void Report(FileOperationProgress progress)
    {
        if (_state != ToastState.Running) return;

        ItemsDone = Math.Max(ItemsDone, progress.ItemsDone);
        if (progress.Fraction is { } fraction)
        {
            IsIndeterminate = false;
            Fraction = fraction;
        }

        string count = Loc.Format("S_Toast_ItemsDone", ItemsDone.ToString("N0"));
        string percent = progress.Fraction is { } f ? (f * 100).ToString("0") + "%  ·  " : string.Empty;
        Detail = percent + (progress.CurrentItem is { Length: > 0 } current ? current : count);
    }

    internal void Finish(FileOperationResult result)
    {
        _error = result.Error;
        IsIndeterminate = false;
        Fraction = result.Succeeded && !result.Aborted ? 1 : Fraction;

        State = !result.Succeeded ? ToastState.Failed
            : result.Aborted ? ToastState.Aborted
            : ToastState.Succeeded;

        Detail = State switch
        {
            ToastState.Succeeded => Subtitle + "  ·  " + Loc.Format("S_Toast_ItemsDone", Math.Max(ItemsDone, _request.Sources.Count).ToString("N0")),
            ToastState.Aborted => Loc.Text("S_Toast_AbortedDetail"),
            _ => _error ?? string.Empty,
        };
    }
}

/// <summary>
/// The toasts on screen, shared by every panel: one per copy, move or delete, from its
/// start until a few seconds after it ends.
/// </summary>
/// <remarks>
/// <para>
/// Rename and new folder are left out: they finish before a toast could be read, and a
/// toast for each would be noise over the very rows the user is looking at.
/// </para>
/// <para>
/// Progress arrives on the operation's own thread and is posted to the UI thread. A
/// finished toast is removed by a one-shot timer of its own, which is stopped as it fires,
/// so nothing stays armed once the toasts are gone.
/// </para>
/// </remarks>
public sealed class OperationToasts
{
    private static readonly Lazy<OperationToasts> Singleton = new(() => new OperationToasts());

    public static OperationToasts Instance => Singleton.Value;

    /// <summary>How long a result stays up. Settable for the self-test.</summary>
    public static TimeSpan SuccessLinger { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Failures and cancellations stay longer: they need reading.</summary>
    public static TimeSpan ProblemLinger { get; set; } = TimeSpan.FromSeconds(10);

    public ObservableCollection<OperationToast> Items { get; } = [];

    /// <summary>
    /// Shows a toast for the operation, and returns the request with progress wired to it,
    /// or the request unchanged (and no toast) for an operation that gets none.
    /// </summary>
    public (FileOperationRequest Request, OperationToast? Toast) Begin(FileOperationRequest request)
    {
        // A batch rename gets one too; a single rename is over before it could be read.
        bool batchRename = request.Kind == FileOperationKind.Rename && request.NewNames is { Count: > 1 };
        if (!batchRename && request.Kind is not (FileOperationKind.Copy or FileOperationKind.Move or FileOperationKind.Delete))
            return (request, null);

        var toast = new OperationToast(request);
        Items.Insert(0, toast);

        var dispatcher = Dispatcher.CurrentDispatcher;
        var wired = request with
        {
            OnProgress = progress => dispatcher.BeginInvoke(() => toast.Report(progress)),
        };

        return (wired, toast);
    }

    public void Finish(OperationToast? toast, FileOperationResult result)
    {
        if (toast is null) return;

        // Reports still queued behind this call would land after the result; Report
        // ignores them once the state has moved on.
        toast.Finish(result);

        var timer = new DispatcherTimer
        {
            Interval = toast.State == ToastState.Succeeded ? SuccessLinger : ProblemLinger,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Dismiss(toast);
        };
        timer.Start();
    }

    public void Dismiss(OperationToast toast) => Items.Remove(toast);
}
