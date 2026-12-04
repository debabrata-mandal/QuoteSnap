using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuoteSnap.Contracts;
using QuoteSnap.Desktop.Services;
using QuoteSnap.Desktop.Text;

namespace QuoteSnap.Desktop.ViewModels;

public enum StartOfDayStepKind
{
    Symbols,
    Holdings,
    Navs,
    Quotes,
}

/// <summary>One of the morning's tasks, with how far it has got.</summary>
public sealed partial class StartOfDayStep(StartOfDayStepKind kind, int number, string title, string description, string glyph) : ObservableObject
{
    public StartOfDayStepKind Kind { get; } = kind;

    public int Number { get; } = number;

    public string Title { get; } = title;

    public string Description { get; } = description;

    public string Glyph { get; } = glyph;

    [ObservableProperty]
    public partial StatusLevel Level { get; set; } = StatusLevel.Unknown;

    [ObservableProperty]
    public partial string Status { get; set; } = "Not started";

    [ObservableProperty]
    public partial string? Detail { get; set; }

    [ObservableProperty]
    public partial double Percent { get; set; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; }

    /// <summary>"11:19:47", when the step last started.</summary>
    [ObservableProperty]
    public partial string Started { get; set; } = Display.Missing;

    /// <summary>"4.2 s", how long it took; null when unknown.</summary>
    [ObservableProperty]
    public partial string? Took { get; set; }

    public void Show(StatusLevel level, string status, string? detail, double percent = 0, bool running = false, bool indeterminate = false)
    {
        Level = level;
        Status = status;
        Detail = detail;
        Percent = percent;
        IsRunning = running;
        IsIndeterminate = indeterminate;
    }

    public void ShowTiming(DateTimeOffset? started, DateTimeOffset? finished)
    {
        Started = started is { } at ? Display.When(at) : Display.Missing;
        Took = started is { } from && finished is { } to ? Display.Duration(to - from) : null;
    }
}

/// <summary>A fund in the latest holdings fetch.</summary>
public sealed partial class StartOfDayFund(int schemeCode) : ObservableObject
{
    public int SchemeCode { get; } = schemeCode;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string ScanxScheme { get; set; } = Display.Missing;

    [ObservableProperty]
    public partial StatusLevel Level { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; } = "";

    [ObservableProperty]
    public partial string Holdings { get; set; } = Display.Missing;

    [ObservableProperty]
    public partial string Month { get; set; } = Display.Missing;

    [ObservableProperty]
    public partial string? Error { get; set; }

    public void Show(HoldingFetchFund fund)
    {
        Name = fund.SchemeName;
        ScanxScheme = fund.ScanxScheme ?? Display.Missing;
        Level = fund.Status switch
        {
            HoldingFetchFundStatus.Ok => StatusLevel.Good,
            HoldingFetchFundStatus.NotFound => StatusLevel.Warning,
            HoldingFetchFundStatus.Error => StatusLevel.Bad,
            HoldingFetchFundStatus.Running => StatusLevel.Busy,
            _ => StatusLevel.Unknown,
        };
        Status = HoldingText.FundStatus(fund.Status);
        Holdings = fund.HoldingCount is { } count ? count.ToString("N0", CultureInfo.CurrentCulture) : Display.Missing;
        Month = fund.Month is { } month ? HoldingText.Month(month) : Display.Missing;
        Error = fund.Error;
    }
}

public sealed record StartOfDayQuoteProblem(string Symbol, string Status, string Error);

/// <summary>A stock among the day's biggest moves, "NSE:HDFCBANK-EQ" shown as "HDFCBANK".</summary>
public sealed record StartOfDayMover(string Symbol, string Price, string Change, StatusLevel Level);

public sealed record StartOfDayLogEntry(string Time, StatusLevel Level, string Text);

/// <summary>Runs the morning's tasks in order: Fyers symbols, fund holdings, AMFI NAVs and finally live prices for the holdings.</summary>
public sealed partial class StartOfDayViewModel : ObservableObject
{
    private const int MaxLogEntries = 300;

    private readonly QuoteSnapConnection _connection;
    private readonly Dictionary<int, HoldingFetchFundStatus> _loggedFunds = [];
    private CancellationTokenSource? _cancellation;

    public StartOfDayViewModel(QuoteSnapConnection connection)
    {
        _connection = connection;
        Steps =
        [
            new(StartOfDayStepKind.Symbols, 1, "Refresh symbols", "Downloads the Fyers symbol master used for search and to match holdings to stocks.", "\uE895"),
            new(StartOfDayStepKind.Holdings, 2, "Fetch holdings", "Reads the latest holdings of every fund on the list from ScanX.", "\uE9D2"),
            new(StartOfDayStepKind.Navs, 3, "Refresh NAVs", "Downloads the latest NAVs from AMFI.", "\uE825"),
            new(StartOfDayStepKind.Quotes, 4, "Get quotes", "Gets live prices for every stock the funds hold and estimates today's NAVs.", "\uE8FD"),
        ];
        Funds.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFunds));
        QuoteProblems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasQuoteProblems));
        Log.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLog));
        Gainers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMovers));
        Losers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMovers));
    }

    public bool HasMovers => Gainers.Count > 0 || Losers.Count > 0;

    public bool HasFunds => Funds.Count > 0;

    public bool HasQuoteProblems => QuoteProblems.Count > 0;

    public bool HasLog => Log.Count > 0;

    public ObservableCollection<StartOfDayStep> Steps { get; }

    public ObservableCollection<StartOfDayFund> Funds { get; } = [];

    public ObservableCollection<StartOfDayQuoteProblem> QuoteProblems { get; } = [];

    public ObservableCollection<StartOfDayMover> Gainers { get; } = [];

    public ObservableCollection<StartOfDayMover> Losers { get; } = [];

    /// <summary>Newest first.</summary>
    public ObservableCollection<StartOfDayLogEntry> Log { get; } = [];

    public event EventHandler? NavsRefreshed;

    public event EventHandler? PricesStarted;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunAllCommand), nameof(RunStepCommand), nameof(CancelCommand))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial StatusLevel MessageLevel { get; set; }

    [ObservableProperty]
    public partial string? Message { get; set; }

    /// <summary>"Fetch of today, 11:19:59 · 10 updated · 1 not on ScanX".</summary>
    [ObservableProperty]
    public partial string FundsSummary { get; set; } = "Holdings have never been fetched.";

    /// <summary>"573 of 580 prices · 7 failed · as of today, 11:20:08".</summary>
    [ObservableProperty]
    public partial string QuotesSummary { get; set; } = "No live prices have been requested yet.";

    /// <summary>Shows when each task last ran, unless a run is under way.</summary>
    public async Task ActivateAsync()
    {
        if (IsRunning)
            return;

        await Task.WhenAll(LoadSymbolsAsync(), LoadHoldingsAsync(), LoadNavsAsync(), LoadQuotesAsync());
    }

    private bool CanRun() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAllAsync()
    {
        foreach (StartOfDayStep step in Steps)
        {
            step.Show(StatusLevel.Unknown, "Waiting", null);
            step.ShowTiming(null, null);
        }

        await RunAsync(Steps);
    }

    [RelayCommand(CanExecute = nameof(CanRunStep))]
    private async Task RunStepAsync(StartOfDayStep? step)
    {
        if (step is not null)
            await RunAsync([step]);
    }

    private bool CanRunStep(StartOfDayStep? step) => !IsRunning;

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel() => _cancellation?.Cancel();

    [RelayCommand]
    private void ClearLog() => Log.Clear();

    private async Task RunAsync(IReadOnlyList<StartOfDayStep> steps)
    {
        Message = null;
        IsRunning = true;
        _cancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = _cancellation.Token;
        DateTimeOffset started = DateTimeOffset.Now;
        int warnings = 0;
        AddLog(StatusLevel.Busy, steps.Count > 1 ? "Started the start-of-day run." : $"Started {steps[0].Title.ToLower(CultureInfo.CurrentCulture)}.");
        try
        {
            foreach (StartOfDayStep step in steps)
            {
                DateTimeOffset stepStarted = DateTimeOffset.Now;
                step.ShowTiming(stepStarted, null);
                AddLog(StatusLevel.Busy, $"{step.Number}. {step.Title}: started.");
                StatusLevel level;
                try
                {
                    level = await RunStepAsync(step, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    step.Show(StatusLevel.Warning, "Cancelled", "Stopped following it here; work already started in the service carries on.");
                    step.ShowTiming(stepStarted, DateTimeOffset.Now);
                    AddLog(StatusLevel.Warning, $"{step.Number}. {step.Title}: cancelled.");
                    Report(StatusLevel.Warning, "Cancelled.");
                    return;
                }
                catch (Exception ex)
                {
                    step.Show(StatusLevel.Bad, "Failed", ErrorText.Describe(ex, _connection.Settings.BaseAddress));
                    level = StatusLevel.Bad;
                }

                step.ShowTiming(stepStarted, DateTimeOffset.Now);
                AddLog(level, $"{step.Number}. {step.Title}: {step.Status}{(step.Detail is { } detail ? $" — {detail}" : "")} ({step.Took}).");
                if (level == StatusLevel.Bad)
                {
                    Report(StatusLevel.Bad, steps.Count > 1 ? $"Stopped at step {step.Number}, {step.Title.ToLower(CultureInfo.CurrentCulture)}. Fix the problem and run it again." : $"{step.Title} failed.");
                    return;
                }

                if (level == StatusLevel.Warning)
                    warnings++;
            }

            string took = Display.Duration(DateTimeOffset.Now - started);
            Report(warnings > 0 ? StatusLevel.Warning : StatusLevel.Good, warnings > 0 ? $"Finished in {took}, with problems; see the steps and the log." : $"All done in {took}.");
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            IsRunning = false;
        }
    }

    private Task<StatusLevel> RunStepAsync(StartOfDayStep step, CancellationToken cancellationToken) => step.Kind switch
    {
        StartOfDayStepKind.Symbols => RefreshSymbolsAsync(step, cancellationToken),
        StartOfDayStepKind.Holdings => FetchHoldingsAsync(step, cancellationToken),
        StartOfDayStepKind.Navs => RefreshNavsAsync(step, cancellationToken),
        _ => GetQuotesAsync(step, cancellationToken),
    };

    private async Task<StatusLevel> RefreshSymbolsAsync(StartOfDayStep step, CancellationToken cancellationToken)
    {
        step.Show(StatusLevel.Busy, "Downloading the Fyers symbols…", null, running: true, indeterminate: true);
        FyersSymbolRefreshResult result = await _connection.Client.RefreshSymbolsAsync(cancellationToken);
        step.Show(StatusLevel.Good, $"Downloaded {Display.Count(result.SymbolCount, "symbol")}", $"{Display.Count(result.NseCount, "stock")} on NSE · {result.BseOnlyCount.ToString("N0", CultureInfo.CurrentCulture)} only on BSE", 100);
        return StatusLevel.Good;
    }

    private async Task<StatusLevel> FetchHoldingsAsync(StartOfDayStep step, CancellationToken cancellationToken)
    {
        step.Show(StatusLevel.Busy, "Starting…", null, running: true, indeterminate: true);
        HoldingFetch fetch = await _connection.Client.StartHoldingFetchAsync(cancellationToken);
        _loggedFunds.Clear();
        ShowFetch(step, fetch, log: true);
        Progress<HoldingFetch> progress = new(f => ShowFetch(step, f, log: true));
        HoldingFetch finished = await _connection.WaitForHoldingFetchAsync(fetch.Id, progress, cancellationToken);
        ShowFetch(step, finished, log: true);
        return step.Level;
    }

    private void ShowFetch(StartOfDayStep step, HoldingFetch fetch, bool log)
    {
        StatusLevel level = fetch.Status switch
        {
            HoldingFetchStatus.Completed => StatusLevel.Good,
            HoldingFetchStatus.CompletedWithErrors => StatusLevel.Warning,
            HoldingFetchStatus.Failed => StatusLevel.Bad,
            _ => StatusLevel.Busy,
        };
        bool running = !fetch.Status.IsTerminal();
        step.Show(level, HoldingText.FetchTitle(fetch), HoldingText.FetchDetail(fetch), HoldingText.FetchPercent(fetch), running, running && fetch.TotalFunds == 0);
        ShowFunds(fetch, log);
    }

    private void ShowFunds(HoldingFetch fetch, bool log)
    {
        if (Funds.Count != fetch.Funds.Count || !Funds.Select(f => f.SchemeCode).SequenceEqual(fetch.Funds.Select(f => f.SchemeCode)))
        {
            Funds.Clear();
            foreach (HoldingFetchFund fund in fetch.Funds)
                Funds.Add(new StartOfDayFund(fund.SchemeCode));
        }

        for (int i = 0; i < fetch.Funds.Count; i++)
        {
            HoldingFetchFund fund = fetch.Funds[i];
            Funds[i].Show(fund);
            if (log && fund.Status.IsFinished() && _loggedFunds.GetValueOrDefault(fund.SchemeCode) != fund.Status)
            {
                _loggedFunds[fund.SchemeCode] = fund.Status;
                AddLog(Funds[i].Level, $"{fund.SchemeName}: {Funds[i].Status}{(fund.HoldingCount is { } count ? $", {Display.Count(count, "holding")} for {Funds[i].Month}" : "")}{(fund.Error is { } error ? $" — {error}" : "")}");
            }
        }

        string when = Display.WhenInSentence(fetch.CompletedAt ?? fetch.StartedAt ?? fetch.CreatedAt);
        FundsSummary = fetch.Status.IsTerminal() ? $"Fetch {when} · {HoldingText.FetchDetail(fetch)}" : $"{HoldingText.FetchTitle(fetch)} · started {when}";
    }

    private async Task<StatusLevel> RefreshNavsAsync(StartOfDayStep step, CancellationToken cancellationToken)
    {
        step.Show(StatusLevel.Busy, "Downloading the NAVs from AMFI…", null, running: true, indeterminate: true);
        NavRefreshResult result = await _connection.Client.RefreshNavsAsync(cancellationToken);
        NavsRefreshed?.Invoke(this, EventArgs.Empty);
        string detail = $"Latest NAVs are for {Display.Date(result.LatestNavDate)}";
        if (result.SkippedRows > 0)
        {
            step.Show(StatusLevel.Warning, $"Loaded {Display.Count(result.SchemeCount, "scheme")}", $"{detail} · {Display.Count(result.SkippedRows, "row")} couldn't be read", 100);
            return StatusLevel.Warning;
        }

        step.Show(StatusLevel.Good, $"Loaded {Display.Count(result.SchemeCount, "scheme")}", detail, 100);
        return StatusLevel.Good;
    }

    private async Task<StatusLevel> GetQuotesAsync(StartOfDayStep step, CancellationToken cancellationToken)
    {
        step.Show(StatusLevel.Busy, "Requesting live prices…", null, running: true, indeterminate: true);
        QuoteRequestAccepted accepted = await _connection.Client.StartHoldingQuotesAsync(cancellationToken: cancellationToken);
        PricesStarted?.Invoke(this, EventArgs.Empty);
        if (accepted.InvalidSymbols.Count > 0)
            AddLog(StatusLevel.Warning, $"Skipped {Display.Count(accepted.InvalidSymbols.Count, "invalid symbol")}: {string.Join(", ", accepted.InvalidSymbols)}");
        QuoteRequestDetails request = await _connection.Client.GetAsync(accepted.RequestId, cancellationToken);
        ShowQuotes(step, request);
        Progress<QuoteRequestDetails> progress = new(r => ShowQuotes(step, r));
        QuoteRequestDetails finished = await _connection.WaitForCompletionAsync(request.RequestId, progress, cancellationToken);
        ShowQuotes(step, finished);
        return step.Level;
    }

    private void ShowQuotes(StartOfDayStep step, QuoteRequestDetails request)
    {
        StatusLevel level = request.Status switch
        {
            QuoteRequestStatus.Completed => StatusLevel.Good,
            QuoteRequestStatus.CompletedWithErrors => StatusLevel.Warning,
            QuoteRequestStatus.Failed => StatusLevel.Bad,
            _ => StatusLevel.Busy,
        };
        bool running = !request.Status.IsTerminal();
        step.Show(level, HoldingText.QuotesTitle(request), HoldingText.QuotesDetail(request), HoldingText.QuotesPercent(request), running, running && request.Status == QuoteRequestStatus.Queued);
        ShowQuoteResults(request);
    }

    private void ShowQuoteResults(QuoteRequestDetails request)
    {
        QuotesSummary = $"{request.SucceededCount.ToString("N0", CultureInfo.CurrentCulture)} of {Display.Count(request.TotalSymbols, "price")} · {request.FailedCount.ToString("N0", CultureInfo.CurrentCulture)} failed · requested {Display.WhenInSentence(request.CreatedAt)}{(request.StartedAt is { } from && request.CompletedAt is { } to ? $" · took {Display.Duration(to - from)}" : "")}";
        if (!request.Status.IsTerminal())
            return;

        QuoteProblems.Clear();
        foreach (QuoteResultDto result in request.Results.Where(r => r.Status is QuoteResultStatus.Error or QuoteResultStatus.Invalid).OrderBy(r => r.Symbol, StringComparer.Ordinal))
            QuoteProblems.Add(new StartOfDayQuoteProblem(result.Symbol, result.Status.ToString(), result.Error ?? Display.Missing));

        List<QuoteResultDto> moved = [.. request.Results.Where(r => r.Status == QuoteResultStatus.Ok && r.ChangePercent is not null)];
        ShowMovers(Gainers, moved.Where(r => r.ChangePercent > 0).OrderByDescending(r => r.ChangePercent));
        ShowMovers(Losers, moved.Where(r => r.ChangePercent < 0).OrderBy(r => r.ChangePercent));
    }

    private static void ShowMovers(ObservableCollection<StartOfDayMover> movers, IEnumerable<QuoteResultDto> results)
    {
        movers.Clear();
        foreach (QuoteResultDto result in results.Take(5))
        {
            string symbol = result.Symbol.Split(':', 2)[^1];
            int dash = symbol.LastIndexOf('-');
            if (dash > 0 && symbol.Length - dash <= 3)
                symbol = symbol[..dash];
            string price = result.Ltp is { } ltp ? ltp.ToString("N2", CultureInfo.CurrentCulture) : Display.Missing;
            movers.Add(new StartOfDayMover(symbol, price, HoldingText.DayChange(result.ChangePercent), result.ChangePercent > 0 ? StatusLevel.Good : StatusLevel.Bad));
        }
    }

    private async Task LoadSymbolsAsync()
    {
        try
        {
            FyersSymbolStatus status = await _connection.Client.GetSymbolStatusAsync();
            ShowLast(Steps[0], status.LoadedAt, Display.Count(status.SymbolCount, "symbol"));
        }
        catch (Exception)
        {
            // The status line is a convenience; running the step reports any real problem.
        }
    }

    private async Task LoadHoldingsAsync()
    {
        try
        {
            if (await _connection.Client.GetLatestHoldingFetchAsync() is { } fetch)
            {
                ShowLast(Steps[1], fetch.CompletedAt ?? fetch.CreatedAt, fetch.Status.IsTerminal() ? HoldingText.FetchDetail(fetch) : "Still running");
                Steps[1].ShowTiming(fetch.StartedAt ?? fetch.CreatedAt, fetch.CompletedAt);
                ShowFunds(fetch, log: false);
            }
        }
        catch (Exception)
        {
            // As above.
        }
    }

    private async Task LoadNavsAsync()
    {
        try
        {
            NavStatus status = await _connection.Client.GetNavStatusAsync();
            ShowLast(Steps[2], status.LoadedAt, $"{Display.Count(status.SchemeCount, "scheme")} · latest NAVs are for {Display.Date(status.LatestNavDate)}");
        }
        catch (Exception)
        {
            // As above.
        }
    }

    private async Task LoadQuotesAsync()
    {
        try
        {
            if (await _connection.Client.GetLatestHoldingQuotesAsync() is { } request)
            {
                ShowLast(Steps[3], request.CompletedAt ?? request.CreatedAt, request.Status.IsTerminal() ? HoldingText.QuotesDetail(request) : "Still running");
                Steps[3].ShowTiming(request.StartedAt ?? request.CreatedAt, request.CompletedAt);
                ShowQuoteResults(request);
            }
        }
        catch (Exception)
        {
            // As above.
        }
    }

    /// <summary>Green when the step last ran today, so a glance shows what's still to do this morning.</summary>
    private static void ShowLast(StartOfDayStep step, DateTimeOffset? at, string detail)
    {
        if (at is not { } time)
        {
            step.Show(StatusLevel.Unknown, "Never run", null);
            return;
        }

        bool today = time.ToLocalTime().Date == DateTime.Today;
        step.Show(today ? StatusLevel.Good : StatusLevel.Unknown, today ? "Done today" : "Not run today", detail, today ? 100 : 0);
        if (step.Started == Display.Missing)
            step.Started = Display.When(time);
    }

    private void AddLog(StatusLevel level, string text)
    {
        Log.Insert(0, new StartOfDayLogEntry(DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentCulture), level, text));
        while (Log.Count > MaxLogEntries)
            Log.RemoveAt(Log.Count - 1);
    }

    private void Report(StatusLevel level, string message)
    {
        MessageLevel = level;
        Message = message;
        AddLog(level, message);
    }
}
