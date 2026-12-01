using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Findra.Pipe;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Findra.Startup;

namespace Findra;

// Findra has no main window. It lives in the tray with a capsule on the desktop, so the
// desktop lifetime's default ShutdownMode (OnLastWindowClose) is wrong here - it would quit
// the whole application the moment the search card, which is not the "main window", is
// dismissed. OnExplicitShutdown means the process only exits when something asks it to
// (tray "Quit", or a future Shutdown() call), never as a side effect of a window closing.
public sealed class App : Application
{
    private Shell? _shell;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Nothing here is allowed to throw out of framework initialisation: a failure inside
            // the shell has to leave a log line and a running process, not a launch that dies
            // before anything is on screen to explain itself.
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    _shell = new Shell(this, desktop);
                    _shell.Start();
                }
                catch (Exception ex) { Log.Error("startup", "the shell could not start", ex); }
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>Where the card lands when it is opened from the hotkey rather than from the capsule:
/// centred on the working area, about a third of the way down, which is where the eye already is.
/// Pure, so the arithmetic has a test even though the window it positions cannot have one.</summary>
public static class CardPlacement
{
    public const double FromTop = 0.28;

    /// <summary>The card at its worst case, in physical pixels: the width it always has, and the
    /// height it reaches once a full page of results lands. Placement has to reserve that height
    /// up front, because the card grows in place and is never moved again - clamping against the
    /// empty card puts the grown one off the bottom of a short screen.</summary>
    public static PixelSize GrownSize(double zoom, double scaling) => new(
        (int)Math.Round(SearchCardLayout.WindowWidth * zoom * scaling),
        (int)Math.Round(SearchCardLayout.WindowHeight(SearchCardLayout.MaxRows, true, progress: true) * zoom * scaling));

    public static PixelPoint Centred(PixelRect workingArea, int width, int height)
    {
        int x = workingArea.X + (workingArea.Width - width) / 2;
        int y = workingArea.Y + (int)Math.Round(workingArea.Height * FromTop);
        return CapsulePlacement.Clamp(new PixelPoint(x, y), workingArea, width, height);
    }

    /// <summary>Where a card opened from the hotkey or the tray goes: centred, and kept inside the
    /// monitor at the size it will have with results in it, which is the same worst case
    /// <see cref="CardWindow.PlaceOver"/> already clamps the capsule-opened card against.</summary>
    public static PixelPoint CentredGrown(PixelRect workingArea, double zoom, double scaling)
    {
        PixelSize grown = GrownSize(zoom, scaling);
        return Centred(workingArea, grown.Width, grown.Height);
    }
}

/// <summary>
/// What Findra remembers about updates between launches, and the words that state wears.
///
/// A check runs at most once a day, so on the other twenty-three launches in twenty-four there is
/// no live answer to show. The tag the last successful check returned is kept in the config and
/// turned back into a state here - pure, so both the state and the menu wording have tests.
/// </summary>
public static class UpdateMemory
{
    /// <summary>The state to open with, from the tag the last successful check recorded.</summary>
    public static UpdateState Remembered(string running, string? latestKnown)
    {
        if (string.IsNullOrWhiteSpace(latestKnown)) return UpdateState.NotDue;

        // Compare returns zero both for "the same version" and for "one of these did not parse",
        // so an unparseable remembered tag would otherwise read as "up to date" - a claim made on
        // no information, which spec 9b calls worse than not checking at all.
        // BOTH sides, for that reason and not only the remembered one: a build whose own version
        // does not parse is exactly as uncomparable as a tag that does not, and reporting it
        // "Current" is the same claim on the same absence of information.
        if (!Parses(latestKnown) || !Parses(running)) return UpdateState.Unknown;

        return UpdateCheck.Compare(running, latestKnown) < 0 ? UpdateState.Available : UpdateState.Current;

        static bool Parses(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            string trimmed = s.Trim();
            if (trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V')) trimmed = trimmed[1..];
            return Version.TryParse(trimmed, out _);
        }
    }

    /// <summary>Whether this start is the first on a newer version than the last one that ran.
    /// Not on a first run ever (nothing ran before), and not when either side does not parse.</summary>
    public static bool JustUpdated(string? lastRun, string running) =>
        !string.IsNullOrWhiteSpace(lastRun) && Remembered(lastRun, running) == UpdateState.Available;

    /// <summary>
    /// The tray's update lines, top to bottom. Check for updates is always there, in the same
    /// place, and opens the update window. On the first start after an update a greyed line above
    /// it says which version is running. It has no verb: "Updated to 0.6.1" in the check item's
    /// place was read as an offer to update.
    /// </summary>
    public static IReadOnlyList<TrayLine> TrayLines(string? updatedTo) =>
        updatedTo is null
            ? [new TrayLine("Check for updates", Clickable: true)]
            : [new TrayLine($"Now on {updatedTo}", Clickable: false), new TrayLine("Check for updates", Clickable: true)];
}

/// <summary>One line of the tray menu. A line that is not clickable is drawn greyed.</summary>
public readonly record struct TrayLine(string Text, bool Clickable);

/// <summary>
/// Everything that has to exist for Findra to be running: the settings, the palette in force, the
/// elevated name helper, the capsule, the global hotkey, the tray, and the once-a-day update check.
///
/// Every stage is wrapped on its own. A machine with no shell to hold a tray icon, or one where no
/// hotkey combination is free, is a degraded Findra that still starts and still says what it lost.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class Shell : ISettingsHost
{
    /// <summary>The zoom the capsule and the card are painted at. This is NOT the monitor's DPI:
    /// Avalonia's drawing context already carries the render scaling, so multiplying by it here
    /// would apply it twice and draw a capsule half again too big. A user-facing zoom setting
    /// lands with the settings surface; until then it is one.</summary>
    private const double Zoom = 1.0;

    /// <summary>Long enough that the check never competes with the first frame. It is not on a
    /// keystroke, not on a query, and it blocks nothing whatever it returns.</summary>
    private static readonly TimeSpan UpdateCheckDelay = TimeSpan.FromSeconds(2);

    // One client for the process. The only request Findra ever makes off this machine goes
    // through it (spec 9b).
    private static readonly HttpClient Http = UpdateCheck.CreateClient();

    /// <summary>Cancelled when Findra quits. An update check in flight at that moment is abandoned
    /// without stamping the day as checked, so the next launch still asks.</summary>
    private readonly CancellationTokenSource _shutdown = new();

    private readonly Application _app;
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;

    private Config _config = Config.Default;
    private Palette _palette = Palette.DefaultDark;

    private CapsuleWindow? _capsule;
    private HotkeyHost? _hotkey;
    private TrayIcon? _tray;
    private NativeMenuItem? _showCapsuleItem;
    private CardWindow? _card;

    private UpdateState _update = UpdateState.NotDue;
    private string? _latest;

    /// <summary>The version this start is the first on, when it follows an update; the tray item
    /// says so for the session.</summary>
    private string? _updatedTo;

    /// <summary>For downloading an installer only: no cookies, redirects followed by
    /// <see cref="UpdateDownload"/> itself so every hop is held to GitHub.</summary>
    private static readonly HttpClient DownloadHttp = UpdateDownload.CreateClient();

    // ---- what the settings window and the capsule menu are shown ----
    //
    // Three facts about the machine that are NOT settings, kept here because the only places that
    // can see them are the content loop and the pipe session - and both of those run off the
    // interface thread, where neither surface may reach. Written there, read here, and nothing
    // else depends on them, so a stale read costs one repaint of a status line.
    private volatile bool _everIndexed;
    private volatile bool _indexerAlive;

    /// <summary>The last IndexStatus.Line the status pump produced. The tray's tooltip is built
    /// from it, and a settings window opening between two pumps starts from the counts beside it
    /// rather than from zeroes.</summary>
    private volatile string _indexLine = "";
    private long _indexPending;
    private long _indexIndexed;
    private long _indexDone;
    private string _readingSentence = "";
    private StatusTone _readingTone;

    /// <summary>How many videos Windows cannot decode, and the codec the row would name, last
    /// computed while a settings window was open. The grouped scan behind them runs only then
    /// (see <see cref="ShowOnCapsule"/>), so a settings window opened before the first pump since
    /// launch starts from zero and picks up the real count within the next heartbeat - the same
    /// way <see cref="_indexLine"/> starts from "" for the tray.</summary>
    private long _blockedVideos;
    private string? _blockedCodec;

    /// <summary>How many of <see cref="_blockedVideos"/> need <see cref="_blockedCodec"/> itself.
    /// The row reports this one and not the total, because installing that codec clears exactly
    /// these.</summary>
    private long _blockedForCodec;
    private IReadOnlyList<string> _drives = [];

    // ---- the content index ----
    //
    // TWO CONNECTIONS, ONE FILE. ContentDb wraps a single SQLite connection, which is not safe for
    // concurrent use, and in this process the card reads the index on its own thread while the
    // feeder writes it from the background loop. Write-ahead logging gives one writer and many
    // readers ACROSS connections, so the split is the design's own answer: the feeder owns the
    // writer, the card gets a read-only connection of its own. A shared lock would have been the
    // other answer and the wrong one - it would stall the card behind a long indexing write, which
    // is the one moment the card most needs to answer.
    private ContentDb? _content;        // the writer. Opened FIRST: it creates the schema.
    private ContentDb? _cardStore;      // read-only, lent to every card, disposed by this shell

    // The query encoders, opened once for the process and lent to every card exactly as the
    // read-only store is - an encoder is a hundred milliseconds and a hundred megabytes, and a
    // card is opened dozens of times a day. Null is the ordinary state of a machine that took no
    // model, and it is what makes "just names" a working product rather than a broken one.
    private Semantic? _semantic;
    // What is installed, read from the disk ONCE. It is a fact about files, not a setting, and
    // re-reading it per keystroke would stat seven paths for every letter typed.
    private CapabilitySet _installed;
    private QueueFeeder? _feeder;
    private IndexerHost? _indexer;
    private Task? _contentLoop;

    // Work that has to run against the WRITER connection but is asked for from somewhere else -
    // a download continuation, a settings click. ContentDb.Claim is a thread-id detector rather
    // than a lock, so there is no safe way to touch the writer off the content loop; this hands
    // the work to the loop that owns it and waits for the answer. Drained once a second by the
    // same pump that keeps the indexer's control rows up to date.
    private readonly ConcurrentQueue<PostedWork> _contentWork = new();

    private sealed record PostedWork(Func<ContentDb, int> Work, TaskCompletionSource<int> Done);

    /// <summary>
    /// Run <paramref name="work"/> on the flow that owns the index's writer connection, and give
    /// back what it returned.
    ///
    /// <para>Answers 0 immediately when there is no loop to run on. That is a real state rather
    /// than a defensive one: the first-run screen is answered BEFORE the content index is opened,
    /// so a download that finished in the seconds between the two has nowhere to post to - and it
    /// costs nothing, because <see cref="OpenContentIndex"/> runs the same gate itself as it
    /// starts. A task that never completed would instead leave the download run waiting for ever
    /// on its own re-queue.</para>
    /// </summary>
    private Task<int> OnContentLoopAsync(Func<ContentDb, int> work)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_content is null || _contentLoop is null || _contentLoop.IsCompleted)
        {
            Log.Info("index", "the content index is not open on this flow yet; " +
                              "the re-queue is planned again the next time Findra starts");
            done.SetResult(0);
            return done.Task;
        }

        _contentWork.Enqueue(new PostedWork(work, done));
        // Bounded by the shutdown token as well as by the loop, so quitting mid-download does not
        // leave a continuation parked on a queue nobody will drain again.
        return done.Task.WaitAsync(_shutdown.Token);
    }

    /// <summary>Everything posted since the last pump, on the loop's own thread. A throw is the
    /// caller's answer rather than the loop's death: the queue, the index and every stamp survive,
    /// and the next start plans exactly the same work.</summary>
    private void DrainContentWork(ContentDb db)
    {
        while (_contentWork.TryDequeue(out PostedWork? posted))
        {
            try { posted.Done.TrySetResult(posted.Work(db)); }
            catch (Exception ex)
            {
                Log.Error("index", "work posted to the content loop failed", ex);
                posted.Done.TrySetException(ex);
            }
        }
    }

    public Shell(Application app, IClassicDesktopStyleApplicationLifetime desktop)
    {
        _app = app;
        _desktop = desktop;
    }

    /// <summary>True once the welcome screen is actually on the display. Everything else waits
    /// for it, so a screen that never appeared has to be told apart from one that is up: the
    /// first is a launch that must carry on, the second a launch that must not.</summary>
    private bool _firstRunIsUp;

    /// <summary>
    /// Nothing reads inside files while the welcome screen is on the display.
    ///
    /// <para>The preference from the first act is saved the moment it is answered, and the content
    /// loop used to act on it ten seconds later - so the indexer was reading and embedding files
    /// while 2.9 GB of models was still coming down the wire, over the same disk. On a real install
    /// the rate fell from 57 files a minute to 9 as the download ran.</para>
    ///
    /// <para>So it waits, and the last act asks. "Start reading" clears this; "Later" leaves it set
    /// for the rest of the session, and the preference still says yes, so the next launch reads
    /// without asking again. Anything that explicitly starts reading clears it too - the settings
    /// button and the card's Content pill are both a person saying "now".</para>
    /// </summary>
    private volatile bool _holdReading;

    /// <summary>The welcome screen, for as long as one is on the display. Null before it is built
    /// and again the moment it closes - see <see cref="TheWelcomeScreenIsInTheWay"/>.</summary>
    private FirstRunWindow? _firstRun;

    /// <summary>What was held back has been built. The answer can only arrive once - the screen
    /// guards that itself - but a second call here would be a second tray icon over one process.
    /// </summary>
    private bool _restIsBuilt;

    public void Start()
    {
        Stage("settings", () =>
        {
            _config = Config.LoadFromDisk();

            // Once, and then never again (spec §9b). The marker file can be lost - an antivirus
            // quarantine, a repair - and the truth about how this copy arrived cannot change, so a
            // recorded answer always wins over a fresh look - except a Store package, which is
            // known rather than guessed.
            string source = InstallSource.Resolve(_config, Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "",
                                                  Packaged.IsPackaged);
            if (source != _config.InstallSource)
            {
                _config = _config with { InstallSource = source };
                _config.Save();
                Log.Info("startup", $"install source recorded as {_config.InstallSource}");
            }

            // The first start on a new version says so in the tray, once. Then the installer an
            // update downloaded, or one left over from an update that did not run, goes.
            if (UpdateMemory.JustUpdated(_config.LastRunVersion, Log.Version))
            {
                _updatedTo = Log.Version;
                Log.Info("startup", $"updated from {_config.LastRunVersion} to {Log.Version}");
            }
            if (_config.LastRunVersion != Log.Version)
            {
                _config = _config with { LastRunVersion = Log.Version };
                _config.Save();
            }
            UpdateDownload.Sweep(Paths.Updates);

            IReadOnlyList<Palette> palettes = PaletteStore.LoadFromDisk();
            // Follow Windows is read once, here. Switching the palette live when Windows flips
            // between light and dark mid-session lands with the settings surface in a later plan.
            _palette = Theme.Resolve(_config, Theme.WindowsIsLight(), palettes);
            Log.Info("startup", $"palette '{_palette.Name}' ({(_palette.Light ? "light" : "dark")}), mode {_config.Mode}");

            // What the last successful check found, so a launch that is not due for one still says
            // whether an update is waiting instead of going quiet for the rest of the day.
            _latest = _config.LatestKnownVersion;
            _update = UpdateMemory.Remembered(Log.Version, _latest);
            if (_update is UpdateState.Available or UpdateState.Current)
                Log.Info("startup", _update is UpdateState.Available
                    ? $"the last check found {_latest}, which is newer than {Log.Version}; the tray says so"
                    : $"the last check found {_latest}: up to date");
        });

        bool firstRun = !_config.FirstRunDone;
        foreach (StartupStep step in StartupOrder.Immediate(firstRun)) Run(step);

        // The screen is up and owns the display. Everything else is built from the answer, in
        // OnFirstRunAnswered - because Show() does not block, and carrying on here is what used
        // to put a capsule, a tray icon and a global hotkey behind a window somebody was still
        // reading.
        if (firstRun && _firstRunIsUp) return;

        // The screen was wanted and is not there. Every stage is wrapped, so this is a real path
        // rather than a defensive one, and the answer that would have built the rest is never
        // coming: build it here instead of leaving a process with nothing on screen at all.
        if (firstRun)
        {
            Log.Warn("startup", "the first screen could not be shown; starting the rest of Findra without it");
            foreach (StartupStep step in StartupOrder.WhenTheScreenCouldNotBeShown()) Run(step);
        }
    }

    /// <summary>
    /// The task records an absolute path to findra.exe, and a Store update moves it: until the task
    /// is written again it starts the copy that was replaced, or nothing. Writing it asks for
    /// permission once, which is the same prompt the welcome screen raised. Off the interface
    /// thread, because the query shells out and the prompt waits for a person.
    /// </summary>
    private static void RewriteAStaleHelperTask()
    {
        try
        {
            string target = HelperTask.ExeForThisCopy();
            string? recorded = HelperTask.RecordedExe();
            if (!HelperTask.NeedsRewriting(recorded, target, Packaged.IsPackaged, File.Exists)) return;

            Log.Info("startup", $"the names helper task starts {recorded}, not {target} for this copy " +
                                $"({Environment.ProcessPath}); registering it again");
            // A helper still running from the old folder holds it open; it is asked to stop first.
            HelperTask.Stop();
            Log.Info("startup", HelperTask.Register(target)
                ? "the names helper task now starts this copy"
                : "the names helper task could not be registered again; the next start asks again");
        }
        catch (Exception ex) { Log.Warn("startup", "could not check where the names helper task points: " + ex.Message); }
    }

    /// <summary>
    /// One stage. The default arm THROWS rather than returning quietly: a step added to
    /// <see cref="StartupStep"/> and forgotten here is a stage that silently stops happening, and
    /// on this list that is the tray icon, the hotkey or the content index simply not existing.
    /// </summary>
    private void Run(StartupStep step)
    {
        switch (step)
        {
            // Before the capsule, the tray and the content loop. It decides whether there is
            // anything for the content loop to do, and it is where the one elevated thing Findra
            // needs gets registered - which nothing in the tree did before it existed.
            case StartupStep.FirstRun:
                Stage("first run", ShowFirstRun);
                return;

            // EnsureRunning asks the scheduler to start the helper and then waits up to five
            // seconds for the pipe to answer. On the UI thread that is five seconds of nothing on
            // screen.
            case StartupStep.NamesHelper:
                Stage("names helper", () => _ = Task.Run(() =>
                {
                    RewriteAStaleHelperTask();
                    bool up = HelperTask.EnsureRunning();
                    Log.Info("startup", up
                        ? "the names helper is answering"
                        : "the names helper is not answering; name search will be empty until it is registered");
                }));
                return;

            case StartupStep.Hotkey:
                Stage("hotkey", () =>
                {
                    var host = new HotkeyHost();
                    host.Pressed += () => Dispatcher.UIThread.Post(() => OpenCentred());
                    // Owned before it is started: Start creates a real window, and a throw inside
                    // it would otherwise leave that window with nobody holding it and nobody to
                    // Dispose it.
                    _hotkey = host;
                    host.Start(HotkeyChain.Build(_config.Hotkey, Hotkey.DefaultChain));
                    UiStatus.Write(Environment.ProcessId, host.Landed);
                });
                return;

            case StartupStep.Capsule:
                Stage("capsule", () =>
                {
                    if (_config.ShowCapsule) CreateCapsule();
                    else Log.Info("app", "the capsule is turned off; the hotkey and the tray open the card");
                });
                return;

            case StartupStep.ContentIndex:
                Stage("content index", OpenContentIndex);
                return;

            case StartupStep.Tray:
                Stage("tray", CreateTray);
                return;

            case StartupStep.UpdateCheck:
                Stage("update check", () => _ = Task.Run(async () =>
                {
                    await Task.Delay(UpdateCheckDelay).ConfigureAwait(false);
                    await RunUpdateCheck(manual: false, _shutdown.Token).ConfigureAwait(false);
                }));
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(step), step, "no startup stage arm for this value");
        }
    }

    /// <summary>
    /// Which model files are already here, by name.
    ///
    /// <para>Read once, when the screen is built, rather than per row: it is seven
    /// <c>FileInfo</c> lookups and the painter runs them on every frame. A file that arrives while
    /// the screen is up is the download's own business - <c>FirstRun.Progress</c> credits it - and
    /// the choosing screen is settled by then.</para>
    /// </summary>
    private static IReadOnlySet<string> ModelsOnDisk()
    {
        var here = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (Model m in ModelStore.All)
                if (ModelStore.Present(m)) here.Add(m.File);
        }
        // A models folder that cannot be read is a screen that offers the full download, which is
        // the behaviour this replaced and is safe: the download itself asks the disk again.
        catch (Exception ex) { Log.Warn("models", "could not read what is already on disk: " + ex.Message); }
        return here;
    }

    /// <summary>Build everything the welcome screen held back. Once: a second call would be a
    /// second tray icon and a second capsule over one process.</summary>
    private void StartTheRest()
    {
        if (_restIsBuilt) return;
        _restIsBuilt = true;
        foreach (StartupStep step in StartupOrder.AfterTheScreenIsAnswered()) Run(step);
    }

    private static void Stage(string what, Action body)
    {
        try { body(); }
        catch (Exception ex) { Log.Error("startup", $"the {what} stage failed", ex); }
    }

    // ---- the first screen ---------------------------------------------------------------------

    /// <summary>
    /// Spec §6's screen, shown once, before anything else has been built.
    ///
    /// <para><b>It owns the display until it is answered.</b> Not modal in code - nothing blocks a
    /// thread - but nothing else is built while it is up, and <see cref="OnFirstRunAnswered"/> is
    /// what carries the launch on. It used to be shown and not waited for, and since <c>Show()</c>
    /// does not block, the hotkey, the capsule and the tray were all built behind it: pressing
    /// "Get these" landed in a product that was already running, which made the download somebody
    /// had just asked to watch read as a window in the way of it.</para>
    ///
    /// <para>Closing the screen mid-download still leaves the download running and Findra in the
    /// tray - the screen says so itself. That stays true and is now a choice rather than the only
    /// behaviour.</para>
    /// </summary>
    private void ShowFirstRun()
    {
        // Both read once, before the state is built: the tick list is derived from the disk, so
        // the two have to be looking at the same answer.
        IReadOnlySet<string> onDisk = ModelsOnDisk();
        bool hebrewOffered = Capabilities.HebrewIsOffered(Capabilities.SystemLanguages());

        var state = new FirstRunState
        {
            // Only where there is Hebrew. A 1.5 GB row is a decision, and a Thai machine should
            // not have to make it.
            HebrewOffered = hebrewOffered,
            ContentOn = _config.IndexContent,
            // The limit as it stands, not the default: a reinstall over an existing config must
            // not show five minutes to somebody who chose two hours the last time.
            TranscribeMinutes = _config.TranscribeMinutes,
            CheckUpdates = _config.CheckForUpdates,
            // The chord asked for, until the answer builds the hotkey and NoteHotkey replaces it
            // with the one that actually registered.
            Hotkey = _config.Hotkey,
            // What is actually in the Run key, not a default: a reinstall over an existing entry
            // must not show the switch off while the entry is there.
            StartAtLogon = Autostart.IsSet(),
            // And what is actually in the models folder. An uninstall keeps the models unless the
            // purge box is ticked, so a reinstall commonly meets a machine that already has all
            // 2.9 GB - and this screen used to offer to fetch every byte of it again.
            OnDisk = onDisk,
            // Ticked to match. A row that says "installed" and sits unticked is a control whose
            // two positions mean the same thing: what Findra can read comes from the files on
            // disk, and this selection only decides what is fetched.
            Chosen = FirstRun.AlreadyChosen(onDisk, hebrewOffered),
        };

        var window = new FirstRunWindow(state, _palette);
        window.Answered += answer => OnFirstRunAnswered(window, answer);
        // Nothing reads until the last question is answered - see _holdReading. Set BEFORE the
        // answer can arrive, because the content loop is built from that answer and would
        // otherwise read the flag before it was written.
        _holdReading = true;
        window.StartReadingRequested += () =>
        {
            Log.Info("index", "the welcome screen was answered with \"Start reading\"; the first pass begins now");
            _holdReading = false;
        };
        // Held, and let go when it closes, because until then it is the only door into Findra.
        // The rest of the product IS built from the answer - names are searchable seconds later
        // and nobody should wait on 2.9 GB for their filenames - but a card opened over a running
        // download is a second Findra in front of the one that is still setting itself up.
        // "Open settings" on the answered page. Opened once the screen has gone, because until
        // then it is the only door in and OpenSettings would only bring it forward again.
        bool settingsAfter = false;
        window.SettingsRequested += () => settingsAfter = true;
        window.Closed += (_, _) =>
        {
            _firstRun = null;
            _firstRunIsUp = false;
            WhenTheWelcomeScreenIsGone(window);
            if (settingsAfter) Dispatcher.UIThread.Post(() => OpenSettings());
        };
        window.Show();
        // The gate is taken AFTER Show, and this is the same rule _firstRunIsUp is written under.
        // Taken before it, a window that threw on its way up would leave the gate closed with
        // nothing behind it: Closed never fires on a window that never opened, so every entry
        // point - the hotkey, the capsule, the tray, Settings - would call Activate on a dead
        // window, see "the screen is in the way", and refuse for the life of the process. The
        // recovery path below would have run and built a product nothing could open.
        _firstRun = window;
        // AFTER Show, because this is what tells Start that the screen really is on the display
        // and the rest of the launch may wait for an answer. Set before it, a window that threw on
        // its way up would leave a process with nothing on screen and nothing to answer.
        _firstRunIsUp = true;
        Log.Info("startup", "the first-run screen is up and has the display; " +
                            "nothing is downloaded and nothing else is built until it is answered");
    }

    /// <summary>
    /// The answer, and everything that follows from it.
    ///
    /// <para>The registration is the part that matters most and the part that is easiest to read
    /// as optional: it happens whatever was chosen, INCLUDING "Not now", because searching by name
    /// is the half of Findra that is always on and it does not work at all without the scheduled
    /// task.</para>
    /// </summary>
    /// <summary>
    /// The welcome screen has left the display, however it left. Two things are settled here that
    /// nothing else could settle, and both used to be left dangling.
    ///
    /// <para><b>A screen closed without an answer still has to hand the launch on.</b> The X, the
    /// taskbar and Alt+F4 are never disabled - the screen says so itself - and none of them raise
    /// <c>Answered</c>. Everything held back was waiting on that answer, so the process was left
    /// running with no window, no tray icon, no hotkey and no capsule: invisible, and endable only
    /// from the task manager. Nothing wrote <c>FirstRunDone</c>, so the screen is asked again on
    /// the next launch, which is the right outcome for a question nobody answered.</para>
    ///
    /// <para><b>And a hold nobody can release has to be released here.</b> Reading is held from
    /// the moment the screen goes up, and only "Start reading" lets it go. That is right while the
    /// question is on screen and right for "Later", which is somebody choosing to defer for the
    /// session - but a screen that never ASKED (reading was off in the first act, or it was closed
    /// before the last one) has nobody to let it go, and the hold would then outlive the screen for
    /// the whole session. The Content switch in the capsule's menu and the one in Settings would
    /// both read as on and read nothing, which is the dead-control defect again with no control to
    /// point at.</para>
    /// </summary>
    private void WhenTheWelcomeScreenIsGone(FirstRunWindow window)
    {
        if (!_firstRunWasAnswered)
        {
            Log.Warn("startup", "the welcome screen was closed without an answer; starting the " +
                                "rest of Findra, and it will ask again on the next launch");
            foreach (StartupStep step in StartupOrder.WhenTheScreenWasClosedUnanswered()) Run(step);
        }

        bool asked = false;
        try { asked = window.AskedAboutReading; }
        catch (Exception ex) { Log.Warn("startup", "the welcome screen would not say whether it asked: " + ex.Message); }

        if (_holdReading && !asked)
        {
            Log.Info("index", "the welcome screen went without asking about reading; the hold on it is released");
            _holdReading = false;
        }
    }

    /// <summary>Whether <see cref="OnFirstRunAnswered"/> ran. The screen's own <c>Closed</c> cannot
    /// tell an answer from a dismissal, and the two need opposite recoveries.</summary>
    private bool _firstRunWasAnswered;

    /// <summary>
    /// The work behind the first screen's answer, step by step, with the window's card ticking each
    /// one as it really finishes (<see cref="FirstRunWork"/>). The window waits under the card and
    /// shows the next page only when this ends, however it ends.
    ///
    /// <para>Every step yields a frame after its tick. The work runs on the interface thread, and
    /// without the yield the card would sit on its first step and then vanish.</para>
    /// </summary>
    private async void OnFirstRunAnswered(FirstRunWindow window, FirstRunState answer)
    {
        try
        {
            _firstRunWasAnswered = true;
            _config = FirstRun.Outcome(answer, _config);
            _config.Save();
            Log.Info("startup", "the first-run screen was answered: " +
                                (answer.Chosen.Count == 0
                                    ? "no capabilities"
                                    : string.Join(", ", answer.Chosen.Select(Capabilities.Title))) +
                                ", looking inside files " + (_config.IndexContent ? "on" : "off") +
                                ", update checks " + (_config.CheckForUpdates ? "on" : "off") +
                                ", transcribing up to " + TranscribeLimit.Describe(_config.TranscribeMinutes));

            string exe = Environment.ProcessPath ?? "";
            if (answer.StartAtLogon) Autostart.Set(exe); else Autostart.Clear();
            window.StepDone(FirstRunWork.SavingStep);
            await FirstRunWindow.Frame();

            // The names helper first, and immediately: it is the one thing that does not wait for
            // the download, because searching by name works with nobody's models. Its Windows prompt
            // comes up now, and waiting for the answer runs beside the next step.
            Task helper = RegisterAndStartHelper(HelperTask.ExeForThisCopy());

            // And now the rest of Findra - the hotkey, the capsule, the content index, the tray and
            // the update check - which have been waiting for this answer rather than appearing
            // behind the screen while it was being read.
            StartTheRest();
            // The page that follows the answer names the hotkey, and the chord that registered is
            // not always the one configured: the chain takes the first Windows gives it.
            window.NoteHotkey(_hotkey?.Landed);
            window.StepDone(FirstRunWork.HotkeyStep);
            await FirstRunWindow.Frame();

            await helper;
            window.StepDone(FirstRunWork.NameSearchStep);
            await FirstRunWindow.Frame();

            IReadOnlyList<Model> wanted = FirstRun.Wanted(answer);
            // Always, even when it is empty: the bars are drawn from what is NOT being fetched as
            // much as from what is, so a selection already on disk shows full rather than "0 of 2".
            window.NoteFetching(wanted);
            if (wanted.Count == 0)
            {
                // Everything chosen is already here - a reinstall, or somebody who took the same
                // capabilities from `--models install` first. The startup gate has already planned
                // whatever they owe the index, so there is nothing to fetch and nothing to queue.
                Log.Info("models", "everything chosen is already on disk; nothing was fetched");
                window.NoteFinished("");
            }
            else _ = FetchFirstRunAsync(window, wanted);
            window.StepDone(FirstRunWork.DownloadStep);
            await FirstRunWindow.Frame();
        }
        catch (Exception ex)
        {
            Log.Error("startup", "setting Findra up after the welcome screen did not finish", ex);
        }
        finally
        {
            window.EndWork();
        }
    }

    /// <summary>
    /// Register the scheduled task and START it, in this session.
    ///
    /// <para>The second half is the one nothing in the tree had. <c>Start</c>'s <c>names helper</c>
    /// stage already ran <c>EnsureRunning</c>, before this screen was answered, against a task that
    /// did not exist - so without this the task is created and the helper does not run until the
    /// next logon. Name search, the part that is always on and the thing that makes "Not now" a
    /// safe answer, would be dead for the whole of somebody's first session with Findra.</para>
    ///
    /// <para>Off the interface thread, because <c>HelperTask.Register</c> raises the UAC prompt
    /// itself (<c>UseShellExecute</c> with <c>runas</c>) and then waits for it. A refused prompt
    /// throws <c>Win32Exception 1223</c> into Register's own catch and returns false - a decision,
    /// not a fault, so it is logged and the recovery is left to Settings.</para>
    /// </summary>
    private static Task RegisterAndStartHelper(string exe) => Task.Run(() =>
    {
        HelperTaskState state = HelperTask.Query().State;
        string? recorded = state == HelperTaskState.Registered ? HelperTask.RecordedExe() : null;
        bool registered = !FirstRun.NeedsHelperRegistration(state, recorded, exe, Packaged.IsPackaged, File.Exists)
                          || HelperTask.Register(exe);

        if (registered && HelperTask.EnsureRunning())
            Log.Info("startup", "the names helper is answering");
        else
            Log.Warn("startup", "the names helper is not answering; " +
                                "Settings > Opening it can register it again");
    });

    /// <summary>
    /// The first-run download, from the interface, with its progress on the screen that asked for
    /// it.
    ///
    /// <para>Awaited inside a task whose exceptions are CAUGHT here rather than left on an
    /// unobserved <c>Task</c>, which is the whole point: a dropped network raises an
    /// <c>HttpRequestException</c> that <c>ModelDownloader</c> does not catch, and on screen an
    /// unobserved throw is a progress bar that simply stops.</para>
    /// </summary>
    private async Task FetchFirstRunAsync(FirstRunWindow window, IReadOnlyList<Model> wanted)
    {
        string dir = ModelStore.Dir;
        Log.Info("models", $"first run: fetching {wanted.Count.ToString(CultureInfo.InvariantCulture)} file(s), " +
                           $"{Sizes.Human(ModelStore.TotalBytes(wanted))}, into {dir}");
        string problem = "";
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,   // a 1.5 GB file over a slow line is not a hung request
            };

            IReadOnlyList<DownloadOutcome> outcomes = await FirstRunDownloads.RunAsync(
                wanted, dir, ModelDownloader.Http(http),
                p => Dispatcher.UIThread.Post(() => window.NoteProgress(p)),
                RequeueWhatArrivedAsync, _shutdown.Token).ConfigureAwait(false);

            foreach (DownloadOutcome o in outcomes)
                if (!o.Complete)
                {
                    Log.Warn("models", $"{o.Model.File} did not finish - {o.Problem}; what arrived is kept");
                    // The FIRST failure is the one shown. A screen carrying seven of them has no
                    // room for anything else, and they are all the same fault seen seven times.
                    if (problem.Length == 0) problem = o.Problem ?? "the download did not finish";
                }
        }
        catch (OperationCanceledException)
        {
            // Findra quitting, not a fault: the .part files stay and the next run resumes.
            Log.Info("models", "the download stopped when Findra quit; what arrived is kept");
            return;
        }
        catch (Exception ex)
        {
            Log.Error("models", "the first-run download could not run", ex);
            problem = ex.Message;
        }

        Dispatcher.UIThread.Post(() => window.NoteFinished(problem));
    }

    /// <summary>
    /// Make room for the query encoders after models have arrived.
    ///
    /// <para>The encoders are prepared once, in <c>StartTheRest</c> - which the first-run path runs
    /// BEFORE the download it just agreed to, against an empty models folder, and gets no
    /// <c>Semantic</c> at all. Without one here, the first content search that person ever ran
    /// came back empty while the indexer filled the index with answers nothing could ask for.</para>
    ///
    /// <para>Nothing is loaded here. An empty <c>Semantic</c> is created if there is none, and the
    /// pump opens each encoder once the index holds something it can match
    /// (<see cref="OpenTheQueryEncodersTheIndexNowNeeds"/>). A slot is filled, never replaced, so a
    /// card part-way through a query keeps the session it is using.</para>
    /// </summary>
    private void MakeRoomForTheQueryEncoders(CapabilitySet installed)
    {
        Interlocked.Exchange(ref _kindsSeen, -1);   // a new capability may want vectors already there
        if (_semantic is not null) return;

        Semantic? made;
        try { made = Semantic.For(installed); }
        catch (Exception ex)
        {
            Log.Error("models", "the query side could not be prepared after the download", ex);
            return;
        }
        if (made is null) return;

        // The field is read from the interface thread when a card is built, so it is written from
        // there too.
        Dispatcher.UIThread.Post(() =>
        {
            if (_semantic is not null) { made.Dispose(); return; }
            _semantic = made;
        });
    }

    /// <summary>The kinds file's length when the pump last looked, or -1 to look again.</summary>
    private long _kindsSeen = -1;
    private int _encodersOpening;

    /// <summary>
    /// Open an installed query encoder the moment the index first holds something it can match.
    ///
    /// <para>On the pump, every second, and nearly free: it stops at once when both encoders are
    /// open, and otherwise stats the kinds file and does nothing more unless it has grown. Growth
    /// is the only moment a new encoder can become worth opening, and what is installed is read
    /// from disk then, because <c>findra --models install</c> is another process and this one's
    /// <c>_installed</c> never hears about it. The load itself - seconds, about a gigabyte for
    /// meaning - runs off the loop, so the capsule never stalls. A search during it answers by
    /// names and words and gains meaning and pictures when it finishes; nobody waits.</para>
    /// </summary>
    private void OpenTheQueryEncodersTheIndexNowNeeds(ContentDb db)
    {
        if (_semantic is { Text: not null, Image: not null }) return;

        // The file the index names: a compaction moves the rows to a new one. A shorter file after
        // a compaction is a change like any other, and costs one look. Read through the writer
        // this flow owns, never the card's connection, which a card may be querying right now.
        string vectors;
        try { vectors = db.VectorsPath(); }
        catch { return; }
        long length;
        try { var f = new FileInfo(vectors + ".kinds"); length = f.Exists ? f.Length : 0; }
        catch { return; }
        if (length == Interlocked.Read(ref _kindsSeen)) return;
        if (Interlocked.Exchange(ref _encodersOpening, 1) == 1) return;
        Interlocked.Exchange(ref _kindsSeen, length);

        _ = Task.Run(async () =>
        {
            try
            {
                (bool Words, bool Pictures) held = ContentBranch.Holds(VectorStore.KindsOnDisk(vectors));
                if (!held.Words && !held.Pictures) return;
                CapabilitySet installed = CapabilitySet.Installed();

                Semantic? semantic = _semantic;
                if (semantic is null)
                {
                    // Nothing was installed when this session started. The field is written on the
                    // interface thread, where cards read it, and which one it holds is settled
                    // there BEFORE anything loads: the one that loses is still empty, so disposing
                    // it cannot close an encoder somebody is opening.
                    Semantic? made = Semantic.For(installed);
                    if (made is null) return;
                    semantic = await Dispatcher.UIThread.InvokeAsync(() => _semantic ??= made);
                    if (!ReferenceEquals(semantic, made)) made.Dispose();
                }

                (bool words, bool pictures) = semantic.OpenWhatIsNeeded(installed, held);
                if (words || pictures)
                    Log.Info("models", "query encoder opened now the index holds something for it: " +
                                       (words ? "meaning " : "") + (pictures ? "pictures" : ""));
            }
            catch (Exception ex) { Log.Error("models", "a query encoder could not be opened", ex); }
            finally { Interlocked.Exchange(ref _encodersOpening, 0); }
        });
    }

    /// <summary>
    /// Re-queue what a newly-arrived capability can now read, ON THE FLOW THAT OWNS THE WRITER.
    ///
    /// <para>This is why <c>FirstRunDownloads.RunAsync</c> takes a callback and no
    /// <c>ContentDb</c> at all.
    /// <c>ContentDb.Claim</c> is a thread-id detector rather than a lock, so the second flow to
    /// reach the writer connection gets an <c>InvalidOperationException</c> - and a download
    /// continuation calling <c>CapabilityGate.Apply</c> directly would be that second flow,
    /// throwing inside a handler nobody is watching. <see cref="OnContentLoopAsync"/> hands the
    /// work to the loop that holds the connection and waits for its answer.</para>
    /// </summary>
    private async Task RequeueWhatArrivedAsync()
    {
        CapabilitySet installed = CapabilitySet.Installed(ModelStore.Dir);
        _installed = installed;
        MakeRoomForTheQueryEncoders(installed);

        // What READS, not what is on disk: an add-on turned off owes no backlog, and planning one
        // for it would queue its files on every launch for a child that skips them again.
        CapabilitySet reading = installed.Without(AddOns.Off(_config));
        int requeued = await OnContentLoopAsync(db =>
            CapabilityGate.Apply(db, CapabilityGate.Plan(reading, CapabilityGate.StampsIn(db)))
            + AddOns.CatchUp(db, reading))
            .ConfigureAwait(false);

        Log.Info("models", requeued > 0
            ? $"{requeued.ToString("N0", CultureInfo.InvariantCulture)} file(s) were queued for what Findra can now read"
            : "nothing new to queue - the files these models cover have already been read");

        CapabilitySet shown = installed;
        Dispatcher.UIThread.Post(() => SettingsWindow.Open?.UseInstalled(shown));
    }

    // ---- the content index ------------------------------------------------------------------------

    /// <summary>How long one journal batch is allowed to gather before it is written.</summary>
    private static readonly TimeSpan FlushEvery = TimeSpan.FromMilliseconds(400);

    /// <summary>Or this many events, whichever comes first.</summary>
    private const int MaxEventsPerBatch = 500;

    /// <summary>How many files one enumerate frame carries. Large enough that a real disk is a few
    /// hundred frames rather than tens of thousands, small enough that no single frame is a
    /// megabyte of JSON.</summary>
    private const int EnumerateBatch = 1000;

    /// <summary>Between attempts to reach the helper, and the floor between two walks of the same
    /// volume. A walk that keeps failing must cost one attempt a minute, not a busy loop.</summary>
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WalkNoOftenThan = TimeSpan.FromSeconds(60);

    /// <summary>How often the indexer's control rows and the capsule's line are refreshed while
    /// this loop is waiting for a helper it cannot reach. One small read of a local file a second
    /// is what the card already costs itself; a capsule that only learns the queue moved every
    /// thirty seconds looks stuck for twenty-nine of them.</summary>
    private static readonly TimeSpan PumpEvery = TimeSpan.FromSeconds(1);

    /// <summary>How often a session that keeps failing is allowed to say so again. Every retry is
    /// a line every thirty seconds; once per process is the silence that hides a fault for a whole
    /// session. Five minutes is roughly ten attempts per line, which reads as "still broken"
    /// without burying anything else in the log.</summary>
    private static readonly TimeSpan SessionFailureEvery = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Record that one attempt to feed the queue from the journal failed, and return the running
    /// total. Accumulated in the index, like <c>journal:dropped</c>, so it survives the process
    /// that could not reach the helper - <c>--searchindex</c> is usually run from a different
    /// terminal, after the fact, by somebody asking why nothing is being indexed.
    ///
    /// <para>Never fatal. This is the failure path; a store that cannot record it must not turn a
    /// retry into a crash.</para>
    /// </summary>
    private static long NoteSessionFailed(ContentDb db, Exception ex)
    {
        try
        {
            long before = long.TryParse(db.Get("index:sessionfailures"), NumberStyles.Integer,
                                        CultureInfo.InvariantCulture, out long had) ? had : 0;
            long now = before + 1;
            db.Set("index:sessionfailures", now.ToString(CultureInfo.InvariantCulture));
            db.Set("index:sessionfailure", ex.GetType().Name + ": " + ex.Message);
            return now;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Open the process's stores and start the loop that decides what is indexed.
    ///
    /// ORDER MATTERS. The writer is opened first because it is what creates the file, the schema
    /// and any migration; a read-only open against a database that does not exist yet fails, and
    /// the card would then spend the session saying the index is not open.
    /// </summary>
    private void OpenContentIndex()
    {
        ContentDb writer = ContentDb.OpenOrRebuild();
        _content = writer;

        // Recorded in the index itself, not just on this instance. The card reads through its OWN
        // connection, and WasRebuilt is a fact about the open that rebuilt the file - it cannot
        // cross a connection boundary. Written on every launch, so the notice is about THIS
        // session and does not haunt every later one.
        try { writer.Set("index:rebuilt", writer.WasRebuilt ? "1" : "0"); } catch { }

        if (writer.WasRebuilt)
            Log.Error("index", $"the content index could not be read and was rebuilt from nothing at {writer.Path}; " +
                               "what was indexed before is gone and the disk is walked again");

        // The card's own read-only connection. Write-ahead logging is what makes a second
        // connection safe while the feeder writes; an in-memory store has no file to open twice,
        // and a read-only ":memory:" would be a different, empty database.
        if (!string.Equals(writer.Path, ":memory:", StringComparison.Ordinal))
        {
            try { _cardStore = new ContentDb(writer.Path, readOnly: true); }
            catch (Exception ex)
            {
                // A null store is a supported state: the card says the index is not open in this
                // session rather than showing an empty one.
                Log.Warn("index", "the card gets no read-only view of the index this session :: " + ex.Message);
            }
        }

        // The model-backed half of a content query. Each encoder opens here only when the index
        // already holds something it can match, and then before the first query rather than in
        // front of somebody who has already typed. The rest open from the pump when their first
        // vector lands (OpenTheQueryEncodersTheIndexNowNeeds). A machine that took nothing gets no
        // Semantic, and one whose models sit unused - "Just names" after a reinstall that kept
        // them - loads nothing: e5 at full precision is about a gigabyte on the processor.
        // A removal an earlier session could not finish, before anything opens a model.
        try { AddOns.SweepLeftovers(writer, ModelStore.Dir); }
        catch (Exception ex) { Log.Warn("models", "could not finish removing model files from an earlier session :: " + ex.Message); }
        _installed = CapabilitySet.Installed();
        _semantic = Semantic.For(_installed);
        (bool heldWords, bool heldPictures) = ContentBranch.Holds(VectorStore.KindsOnDisk(writer.VectorsPath()));
        _semantic?.OpenWhatIsNeeded(_installed, (heldWords, heldPictures));
        Log.Info("models", _semantic is null
            ? "no query encoder this session - content search answers with the words in your files"
            : _semantic.Text is null && _semantic.Image is null
                ? "no query encoder opened yet - the index holds nothing they could match; they open when it does"
                : "query encoders ready: " + (_semantic.Text is null ? "" : "meaning ") + (_semantic.Image is null ? "" : "pictures"));

        // Before the content loop, and this is not a stylistic choice. QueueFeeder holds the
        // writer across a whole ContentDb.Scope, and ContentDb.Claim is a thread-id detector
        // rather than a lock: whichever flow arrives second gets an InvalidOperationException.
        // Running the gates here means there is no second flow yet.
        //
        // Once at startup, and here rather than anywhere else. A capability installed by
        // `--models install` is applied by that process on its own connection; one that arrives
        // while Findra is open is applied by RequeueWhatArrivedAsync, on this same flow. Either
        // way the indexer child reads it: it looks at what is on disk before every file it opens.
        //
        // What this start still owes is anything an earlier one queued and nothing could read.
        // The stamp alone would say that debt was paid - StampsIn is where the index is asked
        // instead.
        try
        {
            CapabilitySet reading = _installed.Without(AddOns.Off(_config));
            int requeued = CapabilityGate.Apply(writer, CapabilityGate.Plan(
                reading, CapabilityGate.StampsIn(writer)));
            requeued += AddOns.CatchUp(writer, reading);
            requeued += CapabilityGate.ApplyLimit(writer, _config.TranscribeMinutes);
            if (requeued > 0)
                Log.Info("models", $"a change to what Findra can read queued {requeued.ToString("N0", CultureInfo.InvariantCulture)} file(s)");
        }
        catch (Exception ex)
        {
            // A backlog that could not be cleared is a capability that finds nothing until the
            // next launch, which is a bad session and not a broken install. The queue, the index
            // and every stamp survive, so the next start plans exactly the same work.
            Log.Error("models", "the re-queue for what Findra can now read did not run this session", ex);
        }

        // One bit, one row, written before anything reads it: the child, IndexStatus and
        // --searchindex all learn the switch from `index:paused`, and the card reads that row
        // rather than the config it has no access to.
        try
        {
            writer.Set("index:paused", _config.IndexContent && !_holdReading ? "0" : "1");
            writer.Set(Indexer.TranscribeMinutesKey, _config.TranscribeMinutes.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) { Log.Warn("index", "the indexer's control rows could not be written :: " + ex.Message); }

        _feeder = new QueueFeeder(writer, () => _config);
        _indexer = new IndexerHost();
        _contentLoop = Task.Run(() => RunContentAsync(_shutdown.Token));

        Log.Info("index", $"the content index is open at {writer.Path}" +
                          (_cardStore is null ? " (writer only)" : " (one writer, one reader)"));
    }

    /// <summary>
    /// The loop that owns the queue. It reconciles what the rules now cover, keeps a subscription
    /// to the helper's journal, runs a first pass over any volume that owes one, and keeps the
    /// indexer child alive while there is work for it.
    ///
    /// Every failure here is a retry, never a throw: a machine with no helper registered still has
    /// a working queue, a running indexer and a card that can search what is already indexed.
    /// </summary>
    private async Task RunContentAsync(CancellationToken ct)
    {
        QueueFeeder? feeder = _feeder;
        ContentDb? db = _content;
        if (feeder is null || db is null) return;

        try
        {
            Log.Info("index", "the queue feeder is running; this process decides what is indexed");

            try { feeder.Reconcile(); }
            catch (Exception ex) { Log.Error("index", "the queue could not be reconciled at startup", ex); }

            while (!ct.IsCancellationRequested)
            {
                PumpIndexer(db);
                try { await OneSessionAsync(db, feeder, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    // Recorded before it is logged, because a number in the index is the half a
                    // person can see without opening a log file: --searchindex prints it.
                    long failures = NoteSessionFailed(db, ex);

                    // NOT Log.Once. Keyed on the exception type, a session failing every thirty
                    // seconds for four hours reported itself in the first minute of the log and
                    // was silent for the rest of the process - which is exactly why this class of
                    // fault is hard to find. It says so again every few minutes, carrying what it
                    // held back, so "still broken" and "broken once" stop reading the same.
                    Log.Repeat("index|session", SessionFailureEvery, "WARN ", "index",
                        "the queue is not being fed from the journal (" +
                        failures.ToString("N0", CultureInfo.InvariantCulture) +
                        " failed session(s) so far) :: " + ex.GetType().Name + ": " + ex.Message);
                }
                // Pumped rather than slept through. With no helper registered there is no session
                // to run, so this is the whole of the loop - and the indexer child is still
                // draining whatever the queue holds. A capsule reporting a count from thirty
                // seconds ago reads as a stall, which is the exact impression spec §3 says the
                // widget must not give.
                bool cancelled = false;
                for (TimeSpan waited = TimeSpan.Zero; waited < RetryEvery; waited += PumpEvery)
                {
                    try { await Task.Delay(PumpEvery, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { cancelled = true; break; }
                    PumpIndexer(db);
                }
                if (cancelled) break;
            }
        }
        finally
        {
            // This loop owns the disposal of both stores. Quit only cancels: it runs on the user
            // interface thread and cannot block there waiting for a walk to unwind, and a store
            // disposed under a write in flight is worse than one the process exit closes for us.
            // Every write here is a committed transaction, so nothing is lost either way.
            // Before the stores are disposed, and it is a cancel rather than a result: whoever
            // posted this is a download continuation, and telling it the re-queue ran when the
            // connection is about to close would be a lie it writes into the log.
            while (_contentWork.TryDequeue(out PostedWork? posted)) posted.Done.TrySetCanceled();

            try { _indexer?.Dispose(); } catch { }
            try { feeder.Dispose(); } catch { }
            try { _cardStore?.Dispose(); } catch { }
            try { _semantic?.Dispose(); } catch { }
            try { db.Dispose(); } catch { }
            Log.Info("index", "the content index is closed");
        }
    }

    /// <summary>One connection to the helper, from subscribe to the stream ending.</summary>
    private async Task OneSessionAsync(ContentDb db, QueueFeeder feeder, CancellationToken ct)
    {
        await using NameClient client = await NameClient.ConnectAsync(TimeSpan.FromSeconds(5), ct)
            .ConfigureAwait(false);

        // Beside the construction, because the counter belongs to the client and not to the
        // feeder: this one starts at zero, and a feeder still holding the last one's total would
        // wait for this session to lose MORE events than the last session ever did before it
        // recorded anything. It also hands the feeder the counter itself, so the decisions that
        // depend on it read it at the moment they are made rather than at the moment this loop
        // last thought to mention it.
        feeder.NoteSessionStarted(() => client.JournalDropped);

        StatusReply status = await client.StatusAsync(ct).ConfigureAwait(false);
        // Every volume the helper reports, not the subset this config chose: the settings window's
        // Drives row offers all of them and ticks the ones that are chosen, so a letter left out
        // here is a disk nobody can turn back on. Walked drives are left out: they are searched by
        // name and never read inside, so there is nothing for the row to turn on.
        _drives = [.. status.Volumes.Where(v => !v.NamesOnly).Select(v => char.ToUpperInvariant(v.Letter).ToString())];
        IReadOnlyList<char> drives = ChosenDrives(_config, status);
        if (drives.Count == 0)
        {
            Log.Warn("index", "the helper reports no volumes to index");
            return;
        }

        // Everything below this line can run for minutes, and this is the flow that owns the
        // writer connection: the settings window's "Start reading now" posts work here, the
        // capsule's line is written here, and the indexer child is started here. All of that used
        // to happen only BETWEEN sessions, so a first pass over a fresh disk - which is the one
        // session everybody's first hour is spent inside - starved every one of them. Pressing
        // the button did nothing, said nothing and left no line in the log.
        //
        // Throttled here rather than in the walk, beside the interval the loop itself keeps, so
        // there is one answer to how often this flow comes round.
        long pumpedAt = 0;
        void Pump()
        {
            if (pumpedAt != 0 && Stopwatch.GetElapsedTime(pumpedAt) < PumpEvery) return;
            pumpedAt = Stopwatch.GetTimestamp();
            PumpIndexer(db);
        }

        // Reconciled here as well as at startup: the startup pass ran before the helper was
        // reachable, so anything that depends on the volume list had nothing to work with then.
        feeder.Reconcile();

        // The pushed events go into this queue as they arrive, so nothing about the writing side
        // can stall the pipe. A stalled reader costs dropped events, which NoteClientDrops turns
        // into an owed walk; a stalled PUMP would cost every name query as well.
        //
        // Started BEFORE the first pass, not after it. A pass over a real disk takes long enough
        // that the client's bounded receive channel would otherwise fill and start evicting during
        // it - which owes a fresh walk, which is another pass, on a machine that is merely busy.
        // Nothing is subscribed yet, so this reads nothing until the pass below asks for it, and
        // the events it collects are consumed after the pass has stamped its position, which keeps
        // the position moving only forwards.
        var arrived = new ConcurrentQueue<JournalEvent>();
        var full = new SemaphoreSlim(0, 1);
        Task reader = Task.Run(async () =>
        {
            await foreach (JournalEvent e in client.JournalAsync(ct).ConfigureAwait(false))
            {
                arrived.Enqueue(e);
                if (arrived.Count >= MaxEventsPerBatch && full.CurrentCount == 0)
                    try { full.Release(); } catch (SemaphoreFullException) { }
            }
        }, CancellationToken.None);

        var walkedAt = new Dictionary<char, long>();
        await CatchUpAsync(client, feeder, drives, walkedAt, first: true, Pump, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested && !reader.IsCompleted)
        {
            try { await full.WaitAsync(FlushEvery, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            var batch = new List<JournalEvent>();
            while (arrived.TryDequeue(out JournalEvent? e)) batch.Add(e);
            if (batch.Count > 0) feeder.Consume(batch);

            // A batch charges the counter itself, inside the transaction that moves the position
            // those events cover, so this call is the turn with NO events - a receive channel
            // that evicted everything it was handed leaves a hole and no batch to notice it.
            // After EVERY turn, not once at startup: a hole can open at any moment, from a reset
            // marker or from this process stalling under its own interface, and a debt inspected
            // only at launch is a debt nobody collects. It is one small read of the meta table.
            feeder.NoteClientDrops(client.JournalDropped);
            await CatchUpAsync(client, feeder, drives, walkedAt, first: false, Pump, ct).ConfigureAwait(false);

            PumpIndexer(db);
        }

        await reader.ConfigureAwait(false);
    }

    /// <summary>
    /// Walk every volume that owes a full pass. On the first turn that is whatever the subscribe
    /// reply says needs one; afterwards it is whatever has since come to owe one, which is checked
    /// cheaply and acted on rarely.
    /// </summary>
    private static async Task CatchUpAsync(NameClient client, QueueFeeder feeder, IReadOnlyList<char> drives,
                                           Dictionary<char, long> walkedAt, bool first, Action pump,
                                           CancellationToken ct)
    {
        var owed = new List<char>();
        foreach (char v in drives)
        {
            if (!first && !feeder.NeedsFreshWalk(v)) continue;
            // A walk that keeps failing leaves the debt standing, and this loop comes round every
            // 400 ms. One attempt a minute per volume, not two and a half a second.
            if (walkedAt.TryGetValue(v, out long last) &&
                System.Diagnostics.Stopwatch.GetElapsedTime(last) < WalkNoOftenThan) continue;
            owed.Add(v);
        }
        if (owed.Count == 0) return;

        // Re-subscribing gives the CURRENT journal id and position for every volume, which is what
        // a pass has to stamp. It also replaces this session's registration rather than doubling
        // it, and replays whatever gap the stored cursors left.
        SubscribeReply sub = await client.SubscribeJournalAsync(feeder.StoredCursors(), ct).ConfigureAwait(false);
        var resume = new Dictionary<char, VolumeResume>();
        foreach (VolumeResume r in sub.Volumes) resume[char.ToUpperInvariant(r.Volume)] = r;

        foreach (char v in owed)
        {
            if (!resume.TryGetValue(v, out VolumeResume? at)) continue;
            // On the first turn, a volume the helper can simply resume needs no pass: the session
            // has already replayed its gap, and those events arrive through the journal like any
            // other. On later turns the caller has already established that a walk is owed.
            if (first && !at.NeedsFullPass && !feeder.NeedsFreshWalk(v)) continue;

            walkedAt[v] = System.Diagnostics.Stopwatch.GetTimestamp();
            await FirstPass.WalkAsync(client, feeder, v, at, EnumerateBatch, pump, ct).ConfigureAwait(false);
        }
    }

    private static IEnumerable<char> LocalFixedDrives()
    {
        try { return [.. NtfsVolume.Volumes().Where(v => v.Fixed).Select(v => v.Letter)]; }
        catch (Exception ex) { Log.Warn("settings", "the drives could not be listed :: " + ex.Message); return []; }
    }

    /// <summary>Which drives are fed. An empty setting means every volume the helper reports,
    /// which is what a fresh install does and what almost everyone wants.</summary>
    private static IReadOnlyList<char> ChosenDrives(Config config, StatusReply status)
    {
        var live = new List<char>();
        foreach (VolumeStatus v in status.Volumes)
            if (!v.NamesOnly) live.Add(char.ToUpperInvariant(v.Letter));
        if (config.IndexDrives.Length == 0) return live;

        var wanted = new List<char>();
        foreach (string d in config.IndexDrives)
        {
            string t = d.Trim();
            if (t.Length == 0) continue;
            char letter = char.ToUpperInvariant(t[0]);
            if (live.Contains(letter) && !wanted.Contains(letter)) wanted.Add(letter);
        }
        return wanted;
    }

    // What the indexer child was last told, so a setting that has not moved is not a write per
    // turn of a loop that comes round every 400 ms.
    private string _indexerPaused = "";
    private string _indexerPower = "";
    private string _indexerMinutes = "";
    private string? _indexerOff;
    private string? _restartInRow;

    // Every five minutes rather than every pass: the pump comes round every 400 ms and enumerating
    // the platform's transforms is not free.
    private readonly Stopwatch _decoderCheck = Stopwatch.StartNew();

    /// <summary>Keep the indexer child running while there is work and nobody has paused it, and
    /// keep its two control rows matching the settings.</summary>
    private void PumpIndexer(ContentDb db)
    {
        // First, and before the early return below: whoever posted work is waiting on it, and a
        // process with no indexer child yet still has a writer connection they can only reach
        // through here.
        DrainContentWork(db);
        OpenTheQueryEncodersTheIndexNowNeeds(db);

        IndexerHost? host = _indexer;
        if (host is null) return;

        Config cfg = _config;
        // One bit, one row. IndexContent false means the queue does not move, which is the same
        // mechanism the pause switch already used - so the child, IndexStatus and --searchindex
        // need no new concept.
        bool reading = cfg.IndexContent && !_holdReading;
        string paused = reading ? "0" : "1";
        string power = cfg.IndexPower.ToString(CultureInfo.InvariantCulture);
        string minutes = cfg.TranscribeMinutes.ToString(CultureInfo.InvariantCulture);
        try
        {
            if (paused != _indexerPaused) { db.Set("index:paused", paused); _indexerPaused = paused; }
            if (power != _indexerPower) { db.Set("index:power", power); _indexerPower = power; }
            // Read by the child per file rather than captured, so a change to the limit reaches
            // the next recording instead of waiting for a restart.
            if (minutes != _indexerMinutes) { db.Set(Indexer.TranscribeMinutesKey, minutes); _indexerMinutes = minutes; }
            // The add-ons turned off, read by the child per file on the same terms.
            string off = AddOns.Format(AddOns.Off(cfg));
            if (off != _indexerOff) { db.Set(AddOns.OffKey, off); _indexerOff = off; }

            long pending = db.PendingCount();

            // The child is started, never stopped, by this: it watches this process's id and dies
            // with it. That is the whole of the "indexing stops when the app quits" rule, and
            // there is no other lifetime code anywhere.
            if (reading && pending > 0) host.EnsureRunning();

            // A child that is alive and has stopped reporting progress is a hung decoder. The
            // attempt was counted before the file was opened, so killing it now is what lets that
            // file be written off after three tries instead of holding the queue for ever.
            //
            // The child's own age goes in beside the beat, and it is load-bearing: the beat row is
            // written by the CHILD, a killed one leaves its last beat behind, and the restart above
            // is immediate. Judged on the row alone, the replacement started on the next turn is
            // killed microseconds later against its predecessor's beat, and so is the one after
            // that - every 400 ms, for ever, with the file never written off.
            if (IndexerWatch.ShouldRestart(host.Running, reading, pending,
                                           db.Get("indexer:beat"), DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                                           host.SinceStart))
            {
                string current = db.Get("indexer:current") ?? "";
                host.Kill($"the indexer made no progress on {(current.Length > 0 ? current : "the file it was reading")} " +
                          $"for {IndexerWatch.StallSeconds.ToString(CultureInfo.InvariantCulture)} s - restarting it");
            }

            // Installing a codec is the one thing that makes a blocked video readable, and nothing
            // else would ever queue it again: the journal reports files that change, and these do
            // not. Asked here rather than at startup because the Store installs it while Findra is
            // running. The version test is what VideoDecoders' own platform annotation asks for:
            // this window is declared for Windows generally, and the transform enumeration starts
            // at 19041.
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) && _decoderCheck.ElapsedMilliseconds > 5 * 60 * 1000)
            {
                _decoderCheck.Restart();
                string now = VideoDecoders.Fingerprint();
                string was = db.Get(VideoDecoders.Key) ?? "";
                if (now.Length > 0 && was.Length > 0 && now != was)
                {
                    int n = db.RequeueKinds([(int)ResultKind.Video], Indexer.Recheck,
                                            onlyBecauseStartingWith: [Decoders.NoVideoCodec, Decoders.NoContainerReader]);
                    Log.Info("index", $"the video decoders on this machine changed: {n.ToString("N0", CultureInfo.InvariantCulture)} " +
                                      "video(s) that needed a codec are queued to be read");
                }
                if (now.Length > 0 && now != was) db.Set(VideoDecoders.Key, now);
            }

            ShowOnCapsule(db);
        }
        catch (Exception ex)
        {
            Log.Once("index|pump|" + ex.GetType().Name, "WARN ", "index",
                "the indexer could not be kept up to date :: " + ex.Message);
        }
    }

    // What the capsule was last told. Posted only when it changes: the line moves every few
    // seconds and this loop comes round every second, so three of every four posts would repaint
    // the desktop widget to say exactly what it already says.
    private string _capsuleLine = "";
    private IndexProgress _capsulePill;

    /// <summary>
    /// Put the content index's one-line status under the capsule's bar.
    ///
    /// <para>This is what stops the widget looking broken at startup. A queue left over from a
    /// previous session reads "N waiting - indexing is paused while Findra is closed" until the
    /// child comes up, rather than showing a progress bar that does not move (spec §3); an index
    /// that had to be rebuilt says so instead (spec §2a). An empty line draws nothing at all -
    /// <see cref="CapsulePainter"/> skips the whole progress row - which is what keeps an idle
    /// widget from looking busy.</para>
    ///
    /// <para>Read on the content loop's thread, off the writer connection this loop owns, and
    /// posted to the interface thread. The capsule is a window; nothing about it may be touched
    /// from here.</para>
    /// </summary>
    private void ShowOnCapsule(ContentDb db)
    {
        (long pending, long indexed, long failed, long leftOut) = db.Counts();
        // How long until a crashed reader is started again, for every surface - the card reads it
        // through its own connection, so it goes into the index rather than into a field here.
        string restartIn = (_indexer?.RestartIn ?? 0).ToString(CultureInfo.InvariantCulture);
        if (restartIn != _restartInRow) { db.Set(IndexStatus.RestartInKey, restartIn); _restartInRow = restartIn; }
        // The pid is read with the heartbeat because IndexStatus.Alive needs both: the same rows
        // are written by a one-shot drain in some other process, and by this one, and only the
        // recorded pid tells a live child from the last thing a finished drain left behind.
        bool alive = IndexStatus.Alive(db.Get("indexer:beat"), db.Get("indexer:pid"));
        // The ROW, not _config.IndexContent, and this is the same rule the card is written under.
        // The real bit is `IndexContent && !_holdReading`, which is what PumpIndexer writes here -
        // so during the first-run hold the card read the row and said reading was off while the
        // capsule and the tray read the config and said it was on, or worse, that indexing was
        // paused because Findra was closed while the welcome screen was on the display. Two
        // surfaces, two answers, from the one place that is supposed to have one.
        bool reading = db.Get("index:paused") == "0";
        string state = reading ? db.Get("indexer:state") ?? "" : "paused";
        IndexExtra extra = IndexStatus.ExtraFrom(db.Get, leftOut, failed, held: _config.IndexContent && _holdReading);
        string line = IndexStatus.Line(reading, state, pending, indexed,
                                       alive, db.WasRebuilt || db.Get("index:rebuilt") == "1", extra);
        // What Settings says under "Reading now". From the SWITCH, not the row: while the first
        // screen holds reading, the switch is on and the sentence says what it is waiting for.
        string sentence = IndexStatus.Sentence(_config.IndexContent, state, pending, indexed, alive, extra);
        StatusTone tone = IndexStatus.Tone(_config.IndexContent, state, pending, indexed, alive, extra);
        long done = indexed + leftOut + failed;

        // Kept before the early return below. The settings window's Content sentence and the
        // capsule menu's "(not running)" both read these, and neither is asked at the moment the
        // line happens to change.
        _everIndexed = indexed > 0;
        _indexerAlive = alive;
        _indexLine = line;
        Interlocked.Exchange(ref _indexPending, pending);
        Interlocked.Exchange(ref _indexIndexed, indexed);
        Interlocked.Exchange(ref _indexDone, done);
        _readingSentence = sentence;
        _readingTone = tone;

        // And to the settings window if one is open. It reads both for its Content sentence and
        // took them when it opened, so without this the sentence describes the moment somebody
        // arrived rather than the one they are looking at - which is why "Start now" appeared to
        // do nothing. Refresh compares before it repaints, so an unchanged answer costs nothing.
        if (SettingsWindow.Open is { } panel)
        {
            // Only while the window is open - the query is a grouped scan and nothing else needs
            // it, so it never runs on every heartbeat for a window nobody has open.
            long blocked = 0;
            IReadOnlyList<(string Codec, long Count)> byCodec = db.BlockedVideoCodecs();
            foreach ((string codec, long count) in byCodec) blocked += count;
            // The codec with a decoder somebody can install decides the row; otherwise the
            // commonest one, so the row can still report the number. Its OWN count travels beside
            // it, because that is what the row promises: "24 need HEVC" means installing HEVC
            // clears 24. Handing the sum across every codec on the machine to a row that names one
            // of them overstates what that codec can do, and --searchindex - which has always
            // grouped by codec - would then disagree with this surface about the same index.
            (string Codec, long Count) worst = byCodec
                .OrderByDescending(b => VideoCodecStore.ProductFor(b.Codec) is not null)
                .ThenByDescending(b => b.Count)
                .FirstOrDefault();
            // Cached for the next window that opens, on the same terms as _indexPending and
            // _indexIndexed just above.
            Interlocked.Exchange(ref _blockedVideos, blocked);
            Interlocked.Exchange(ref _blockedForCodec, worst.Count);
            Interlocked.Exchange(ref _blockedCodec, worst.Codec);
            Dispatcher.UIThread.Post(() => panel.UseIndexState(indexed > 0, alive, pending, indexed, done, sentence, tone,
                                                              blocked, worst.Codec, worst.Count));
        }
        // The capsule's pill: the same facts as the line, laid out for a label / track / count
        // rather than a sentence. Nothing to show is `default`, which draws no pill at all - not a
        // bar at zero, which is what makes an idle widget feel busy.
        IndexProgress pill = IndexStatus.Pill(reading, db.Get("indexer:kind") ?? "",
                                              pending, indexed, alive, state, extra);

        if (line == _capsuleLine && pill == _capsulePill) return;
        _capsuleLine = line;
        _capsulePill = pill;

        Dispatcher.UIThread.Post(() =>
        {
            // The tray says the same thing as the capsule, and it is refreshed HERE rather than on
            // a timer of its own: this is the one place that knows the line changed, and the guard
            // above means an unchanged answer costs nothing.
            RefreshTooltip();
            CapsuleWindow? capsule = _capsule;
            if (capsule is null) return;
            capsule.Progress = pill;
        });
    }

    // ---- screens ---------------------------------------------------------------------------------

    // The hotkey host exists whether or not the capsule does, so it is the reliable monitor source.
    private Screens? ScreenSource() => _hotkey?.Screens ?? _capsule?.Screens;

    private static PixelRect Fallback => new(0, 0, 1920, 1080);

    // ---- the capsule -----------------------------------------------------------------------------

    private void CreateCapsule()
    {
        Screens? screens = ScreenSource();
        Screen? primary = screens?.Primary ?? screens?.All.FirstOrDefault();

        // Null means never dragged. (0,0) is a position like any other - the top-left corner of
        // the primary monitor - and has to be honoured rather than read as "no saved position".
        bool everPlaced = _config.CapsuleX.HasValue && _config.CapsuleY.HasValue;
        var saved = new PixelPoint(_config.CapsuleX ?? 0, _config.CapsuleY ?? 0);
        Screen? on = screens?.ScreenFromPoint(saved);
        double scaling = (on ?? primary)?.Scaling ?? 1.0;

        // The same clamp the window and its canvas use, so the rectangle this placement reasons
        // about is the rectangle that ends up on the desktop.
        double zoom = CapsulePlacement.Scale(Zoom);
        int w = (int)Math.Round(CapsuleLayout.Width * zoom * scaling);
        int h = (int)Math.Round(CapsuleLayout.Height * zoom * scaling);

        IReadOnlyList<PixelRect> all = screens?.All.Select(s => s.Bounds).ToArray() ?? Array.Empty<PixelRect>();

        PixelPoint at;
        if (everPlaced && all.Count > 0 && CapsulePlacement.IsOnAnyScreen(new PixelRect(saved.X, saved.Y, w, h), all))
        {
            at = saved;
        }
        else
        {
            at = CapsulePlacement.BottomCentre(primary?.WorkingArea ?? Fallback, w, h);
            Log.Info("app", everPlaced
                ? $"the saved capsule position ({saved.X},{saved.Y}) is not on any monitor; it opens at ({at.X},{at.Y}) on the primary screen"
                : $"the capsule has no saved position; it opens at ({at.X},{at.Y}) on the primary screen");
        }

        // Seeded from whatever the content loop last worked out, so a capsule created after the
        // index has already been read - the tray toggle, or a slow first paint - opens carrying
        // the current line instead of a blank one until the queue next moves.
        var capsule = new CapsuleWindow(_palette, Zoom)
        {
            Position = at,
            Progress = _capsulePill,
        };
        capsule.Clicked += OpenFromCapsule;
        capsule.Moved += SaveCapsulePosition;
        // Spec §7 surface 4: palette and content indexing live on the capsule so that most people
        // never open settings. Built at the moment of the click, from the config as it is then.
        capsule.MenuItems = () =>
            CapsuleMenu.Items(_config, PaletteStore.LoadFromDisk(), Theme.WindowsIsLight(), _indexerAlive,
                              _hotkey?.Landed);
        capsule.MenuCommand += OnCapsuleCommand;
        capsule.Show();
        capsule.Position = at;   // Show is entitled to place a window itself; this is the last word
        _capsule = capsule;
        Log.Info("app", $"the capsule is on the desktop at ({at.X},{at.Y})");
    }

    private void SaveCapsulePosition(PixelPoint at)
    {
        _config = _config with { CapsuleX = at.X, CapsuleY = at.Y };
        _config.Save();
    }

    // ---- the card --------------------------------------------------------------------------------

    private CardWindow NewCard(double zoom)
    {
        // The card BORROWS the read-only store and never disposes it: the store outlives every
        // card, and null is a supported state the card already answers with a sentence.
        var card = new CardWindow(_palette, zoom, _cardStore, _semantic, _installed, Opened);
        card.SettingsRequested += OpenSettings;
        // The card cannot write a setting - it reads the index through a read-only connection -
        // so this is where "turn reading back on" from the Content pill actually lands. Through
        // ApplyConfig, so an open settings window shows the switch move rather than keeping a
        // stale view that would write it back off on its owner's next click.
        card.ContentReadingRequested += () =>
        {
            _holdReading = false;
            if (_config.IndexContent) return;
            Log.Info("index", "the card asked for reading inside files to be turned back on");
            ApplyConfig(_config with { IndexContent = true });
        };
        // The reading pill: Settings' "Start reading now", from the card. Both halves, as there -
        // the switch through ApplyConfig so an open settings window shows it move, and a start
        // wakes the indexer through the same call Settings' button makes.
        card.ReadingRequested += start =>
        {
            if (start)
            {
                if (!_config.IndexContent) ApplyConfig(_config with { IndexContent = true });
                ((ISettingsHost)this).StartIndexing();
            }
            else if (_config.IndexContent)
                ApplyConfig(_config with { IndexContent = false });
        };
        card.Closed += (_, _) => { if (ReferenceEquals(_card, card)) _card = null; };
        _card = card;
        return card;
    }

    private void CloseCard()
    {
        CardWindow? card = _card;
        _card = null;
        try { card?.Close(); } catch (Exception ex) { Log.Warn("app", "the card would not close: " + ex.Message); }
    }

    /// <summary>Opening from the capsule dims the capsule's monitor, and the card unfolds so its
    /// field lands exactly where the capsule's bar was.</summary>
    private void OpenFromCapsule()
    {
        if (TheWelcomeScreenIsInTheWay()) return;
        // A second click on the capsule puts the card away: it no longer goes by itself when
        // somebody clicks elsewhere, so the capsule is a toggle like the hotkey.
        if (_card is not null) { CloseCard(); return; }
        if (_capsule is null) return;

        try
        {
            Screens? screens = _capsule.Screens;
            Screen? s = screens?.ScreenFromWindow(_capsule) ?? screens?.Primary;
            double zoom = s is null ? Zoom : CardOverPlacement.FittedZoom(Zoom, s.WorkingArea, s.Scaling);
            CardWindow card = NewCard(zoom);
            if (s is not null) card.ShowDim(s.Bounds, s.Scaling);
            card.PlaceOver(_capsule.Position, zoom, CapsuleWindow.BarRect, s?.Bounds ?? Fallback);
            card.Show();
        }
        catch (Exception ex) { Log.Error("app", "the card could not open from the capsule", ex); _card = null; }
    }

    /// <summary>The open path shared by the hotkey, the tray icon and the tray's Search item. It
    /// dims the monitor under the CURSOR, which is not necessarily the one the capsule rests on -
    /// two open paths, two dim behaviours. Each is a toggle: used while the card is open, it
    /// closes it.</summary>
    /// <summary>
    /// Is the welcome screen still up, and therefore still the only door into Findra?
    ///
    /// <para>Every route that would put another Findra surface on the display asks this first.
    /// There are THREE of them, not two: <see cref="OpenCentred"/> takes the hotkey, the tray icon
    /// and the tray's Search item; <see cref="OpenSettings(Section)"/> takes the tray's Settings
    /// item; and <see cref="OpenFromCapsule"/> is its own path, because opening from the capsule
    /// dims the capsule's monitor and unfolds the card over the capsule's bar rather than centring
    /// it under the cursor. Two open paths, two dim behaviours - and the second one is easy to
    /// miss from the first. The card's own Settings pill and Content pill need nothing, because a
    /// card that cannot be opened cannot ask.</para>
    ///
    /// <para>It RAISES the screen rather than doing nothing at all. A hotkey that silently
    /// refuses is the same defect as a button that does nothing - it leaves somebody pressing it
    /// again - and the honest answer to "why will Findra not open" is the window that is still
    /// asking them something, put back in front where they can see it.</para>
    ///
    /// <para>Nothing here can be run in a test: it is two window methods on a window no test can
    /// build. It is step 8.5 of the run sheet instead.</para>
    /// </summary>
    private bool TheWelcomeScreenIsInTheWay()
    {
        if (_firstRun is not { } welcome) return false;
        try { welcome.Activate(); }
        catch (Exception ex) { Log.Warn("app", "the welcome screen would not come forward: " + ex.Message); }
        return true;
    }

    private void OpenCentred()
    {
        if (TheWelcomeScreenIsInTheWay()) return;
        if (_card is not null) { CloseCard(); return; }

        try
        {
            Screens? screens = ScreenSource();
            Screen? s = screens?.ScreenFromPoint(HotkeyHost.CursorPosition()) ?? screens?.Primary;
            double scaling = s?.Scaling ?? 1.0;
            PixelRect work = s?.WorkingArea ?? Fallback;

            double zoom = CardOverPlacement.FittedZoom(Zoom, work, scaling);
            CardWindow card = NewCard(zoom);
            if (s is not null) card.ShowDim(s.Bounds, s.Scaling);
            // Against the card WITH results in it. It opens empty, but it grows in place the
            // moment the first results land and is never placed again.
            card.Position = CardPlacement.CentredGrown(work, zoom, scaling);
            card.Show();
        }
        catch (Exception ex) { Log.Error("app", "the card could not open", ex); _card = null; }
    }

    // ---- the tray --------------------------------------------------------------------------------

    private void CreateTray()
    {
        var menu = new NativeMenu();

        var search = new NativeMenuItem("Search");
        search.Click += (_, _) => OpenCentred();
        menu.Items.Add(search);

        _showCapsuleItem = new NativeMenuItem("Show capsule")
        {
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = _config.ShowCapsule,
        };
        _showCapsuleItem.Click += (_, _) => ToggleCapsule();
        menu.Items.Add(_showCapsuleItem);

        var settings = new NativeMenuItem("Settings");
        settings.Click += (_, _) => OpenSettings();
        menu.Items.Add(settings);
        menu.Items.Add(new NativeMenuItemSeparator());

        foreach (TrayLine line in UpdateMemory.TrayLines(_updatedTo))
        {
            var item = new NativeMenuItem(line.Text) { IsEnabled = line.Clickable };
            if (line.Clickable) item.Click += (_, _) => OpenUpdateWindow();
            menu.Items.Add(item);
        }

        var quit = new NativeMenuItem("Quit");
        quit.Click += (_, _) => Quit();
        menu.Items.Add(quit);

        var icon = new TrayIcon { Menu = menu, ToolTipText = Tooltip(), IsVisible = true };
        if (TrayIconFactory.Draw() is { } drawn) icon.Icon = drawn;
        icon.Clicked += (_, _) => OpenCentred();

        TrayIcon.SetIcons(_app, new TrayIcons { icon });
        _tray = icon;
        Log.Info("app", "the tray icon is up");
    }

    /// <summary>The tray's tooltip, including what the index is doing. The line is the one the
    /// capsule is already showing, so hovering the tray and glancing at the capsule cannot
    /// disagree.</summary>
    private string Tooltip() => TrayText.Tooltip(Log.Version, _hotkey?.Landed, _update, _latest, _indexLine);

    private void RefreshTooltip()
    {
        if (_tray is not null) _tray.ToolTipText = Tooltip();
    }

    private void ToggleCapsule()
    {
        bool show = !_config.ShowCapsule;
        _config = _config with { ShowCapsule = show };
        _config.Save();
        if (_showCapsuleItem is not null) _showCapsuleItem.IsChecked = show;
        SettingsWindow.Open?.UseConfig(_config);

        if (show)
        {
            if (_capsule is null) Stage("capsule", CreateCapsule);
        }
        else
        {
            CloseCapsule();
            Log.Info("app", "the capsule is turned off; the hotkey and the tray open the card");
        }
    }

    private void CloseCapsule()
    {
        CapsuleWindow? capsule = _capsule;
        _capsule = null;
        try { capsule?.Close(); } catch (Exception ex) { Log.Warn("app", "the capsule would not close: " + ex.Message); }
    }

    private void Quit()
    {
        Log.Info("app", "quitting");
        try { _shutdown.Cancel(); } catch { }
        UiStatus.Clear();
        try { _hotkey?.Dispose(); } catch { }
        _hotkey = null;

        CloseCard();
        try { _capsule?.Close(); } catch { }
        _capsule = null;
        try { _tray?.Dispose(); } catch { }
        _tray = null;

        // The content loop owns both stores and the indexer child, and unwinds on the cancellation
        // above. If it never started, nothing else will close them.
        if (_contentLoop is null)
        {
            try { _indexer?.Dispose(); } catch { }
            try { _feeder?.Dispose(); } catch { }
            try { _cardStore?.Dispose(); } catch { }
            try { _semantic?.Dispose(); } catch { }
            try { _content?.Dispose(); } catch { }
        }

        // Quit means all of Findra: the elevated name helper goes too, and the next launch starts
        // it again. Only Quit - an installer stopping Findra and Windows signing out do their own.
        try { HelperTask.Stop(); } catch (Exception ex) { Log.Warn("app", "the names helper could not be asked to stop: " + ex.Message); }

        Log.Info("app", Log.SessionSummary());
        Log.Flush();
        _desktop.Shutdown();
    }

    // ---- settings ----------------------------------------------------------------------------

    /// <summary>
    /// Open the settings window, or bring the one that is already open to the front. One instance:
    /// a second window is a second view of the same configuration and the two write over each
    /// other on every click.
    ///
    /// <para>The state is built from the config, what is on disk, and what the machine has told us
    /// so far - with one exception. The scheduled-task query shells out to <c>schtasks</c> and
    /// waits up to five seconds, so it is asked for AFTER the window is up and posted back into
    /// it; the row reads "Findra could not tell" for that moment, which is exactly what is true
    /// while nobody has asked.</para>
    /// </summary>
    private void OpenSettings() => OpenSettings(Section.Look);

    private void OpenSettings(Section section)
    {
        if (TheWelcomeScreenIsInTheWay()) return;
        try
        {
            // Already open: bring it forward AND take it to the section that was asked for. A
            // window raised on whichever section it was left on answers the wrong question when
            // the card sent somebody here to find one particular row.
            if (SettingsWindow.Open is { } already) { already.ShowSection(section); already.Activate(); return; }

            var state = new SettingsState(_config)
            {
                Section = section,
                Palettes = PaletteStore.LoadFromDisk(),
                Installed = _installed,
                HebrewOffered = Capabilities.HebrewIsOffered(Capabilities.SystemLanguages()),
                StartsAtLogon = Autostart.IsSet(),
                EverIndexed = _everIndexed,
                IndexerAlive = _indexerAlive,
                Pending = _indexPending,
                Indexed = _indexIndexed,
                Done = _indexDone,
                ReadingSentence = _readingSentence,
                ReadingTone = _readingTone,
                BlockedVideos = _blockedVideos,
                BlockedCodec = _blockedCodec,
                BlockedForCodec = _blockedForCodec,
                // The machine's own fixed volumes as well as the helper's, which reach _drives only
                // once the content loop has connected.
                Drives = SettingsModel.DrivesToOffer(_drives, LocalFixedDrives()),
                WindowsIsLight = Theme.WindowsIsLight(),
                Version = BuildInfo.Version,
                Update = _update,
                Latest = _latest,
            };

            var window = new SettingsWindow(state, this, chord => _hotkey?.Rebind(chord) ?? false);
            window.Changed += OnSettingsChanged;
            window.PaletteChanged += OnPaletteChanged;
            window.Show();

            _ = Task.Run(() =>
            {
                HelperTaskState helper = HelperTask.Query().State;
                Dispatcher.UIThread.Post(() => SettingsWindow.Open?.UseHelperState(helper));
            });
        }
        catch (Exception ex) { Log.Error("settings", "the settings window could not open", ex); }
    }

    /// <summary>
    /// A setting moved. The window has already written config.json - this is the half of the
    /// answer that is not on disk: the palette everything else is painted in, the tray's own tick,
    /// and whether there is a capsule at all.
    /// </summary>
    private void OnSettingsChanged(Config c)
    {
        Config was = _config;
        _config = c;
        NoteAddOnsTurnedOffOrOn(was, c);
        if (_showCapsuleItem is not null) _showCapsuleItem.IsChecked = c.ShowCapsule;

        Palette resolved = Theme.Resolve(c, Theme.WindowsIsLight(), PaletteStore.LoadFromDisk());
        if (!string.Equals(resolved.Name, _palette.Name, StringComparison.OrdinalIgnoreCase))
        {
            // Through the window when there is one: it repaints itself first and then hands the
            // palette back through PaletteChanged, which is what redraws everything that is NOT
            // it. The capsule's own menu can change the palette with no settings window open, and
            // that route has to reach the same handler rather than change nothing on screen.
            if (SettingsWindow.Open is { } window) window.UsePalette(resolved);
            else OnPaletteChanged(resolved);
        }

        if (c.ShowCapsule && _capsule is null) Stage("capsule", CreateCapsule);
        else if (!c.ShowCapsule && _capsule is not null) CloseCapsule();

        // Off means forgotten, on disk too, not merely unused.
        if (was.RememberOpened && !c.RememberOpened)
        {
            (_opened ?? new OpenedHistory(Paths.OpenedFile)).Forget();
            _opened = null;
            Log.Info("search", "remembering opened files is off; the list is deleted");
        }
    }

    private OpenedHistory? _opened;

    /// <summary>What was opened from the card, read from disk the first time a card needs it, or
    /// null when Settings says not to remember.</summary>
    private OpenedHistory? Opened => _config.RememberOpened ? _opened ??= new OpenedHistory(Paths.OpenedFile) : null;

    /// <summary>An add-on turned off records when it went away; one turned back on re-reads what
    /// was read while it was off. On the flow that owns the writer, like every re-queue.</summary>
    private void NoteAddOnsTurnedOffOrOn(Config was, Config now)
    {
        IReadOnlyList<Capability> offBefore = AddOns.Off(was), offNow = AddOns.Off(now);
        if (offBefore.Order().SequenceEqual(offNow.Order())) return;

        CapabilitySet installed = _installed;
        CapabilitySet readingBefore = installed.Without(offBefore), readingNow = installed.Without(offNow);
        long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Task<int> done = OnContentLoopAsync(db =>
        {
            foreach (Capability c in Capabilities.All)
                if (readingBefore.Has(c) && !readingNow.Has(c))
                {
                    AddOns.NoteAway(db, c, at);
                    Log.Info("models", $"{Capabilities.Title(c)} was turned off: it reads nothing new, and what it found stays searchable");
                }
            return AddOns.CatchUp(db, readingNow);
        });
        _ = done.ContinueWith(t =>
        {
            if (t.Exception is { } failed)
                Log.Error("models", "turning an add-on off or on did not reach the content index", failed.GetBaseException());
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Everything painted in the palette except the window that chose it, which today is
    /// the capsule alone - it takes its palette in its constructor and so is made again.
    ///
    /// <para>The tray icon is deliberately NOT here. It is pinned to Mond because it is composited
    /// onto Windows' taskbar rather than onto one of our surfaces, so a change of palette is not
    /// news to it.</para></summary>
    private void OnPaletteChanged(Palette p)
    {
        _palette = p;
        if (_capsule is not null) { CloseCapsule(); Stage("capsule", CreateCapsule); }
        Log.Info("look", $"the palette is now '{p.Name}' ({(p.Light ? "light" : "dark")})");
    }

    /// <summary>A config change made from somewhere other than the settings window. Saved,
    /// applied, and shown to the window when there is one - two views of one configuration must
    /// not be allowed to disagree, because the stale one wins on its owner's next click.</summary>
    private void ApplyConfig(Config next)
    {
        next.Save();
        // The window learns it FIRST. OnSettingsChanged repaints that window in the new palette,
        // and a window still holding the old configuration would draw the tick beside the palette
        // that has just been replaced until the next pointer move.
        SettingsWindow.Open?.UseConfig(next);
        OnSettingsChanged(next);
    }

    /// <summary>The capsule's right-click menu, answered. It switches on
    /// <see cref="MenuEntry.Command"/> and never on a display string.</summary>
    private void OnCapsuleCommand(string command)
    {
        const string palettePrefix = "palette:";
        if (command.StartsWith(palettePrefix, StringComparison.Ordinal))
        {
            string name = command[palettePrefix.Length..];
            // The side actually in use, which is the side the menu offered. Writing the other one
            // would save a palette and change nothing on screen.
            bool light = _config.Mode switch
            {
                ThemeMode.AlwaysDark => false,
                ThemeMode.AlwaysLight => true,
                _ => Theme.WindowsIsLight(),
            };
            ApplyConfig(light ? _config with { LightPalette = name } : _config with { DarkPalette = name });
            return;
        }

        switch (command)
        {
            case "content": ApplyConfig(_config with { IndexContent = !_config.IndexContent }); return;
            case "hidecapsule":
                ApplyConfig(_config with { ShowCapsule = false });
                Log.Info("app", "the capsule was hidden from its own menu; the hotkey and the tray open the card");
                return;
            case "settings": OpenSettings(); return;
            case "quit": Quit(); return;
            default:
                Log.Warn("app", $"the capsule menu asked for '{command}', which the shell does not know");
                return;
        }
    }

    // ---- what a settings click asks the machine for ------------------------------------------
    //
    // The only place in Findra where a settings click reaches the operating system. Every one of
    // these is a call into Avalonia, the registry, schtasks or the network, so none of them has a
    // test - SettingsActionTests proves the click gets HERE, and the end-to-end checklist is what
    // proves each of these does the right thing once it has.

    void ISettingsHost.OpenPalettesFile(string path)
    {
        PaletteStore.EnsureOnDisk();           // it may never have been written
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("settings", "could not open palettes.json: " + ex.Message); }
    }

    void ISettingsHost.BeginChordCapture() { /* the window handles keys; nothing to do here */ }

    void ISettingsHost.SetAutostart(bool on)
    {
        string exe = Environment.ProcessPath ?? "";
        if (on) Autostart.Set(exe); else Autostart.Clear();
    }

    void ISettingsHost.RegisterHelper()
    {
        // Marked BEFORE the task starts, on the thread that got the click, so a second click
        // cannot slip in while the first is still being scheduled. Two clicks here used to mean
        // two elevated schtasks calls and two stacked UAC prompts.
        Waiting(ControlId.Helper, true);
        _ = Task.Run(() =>
        {
            try
            {
                // Register raises the one UAC prompt itself (runas), so this must not be on the UI
                // thread. A refused prompt throws Win32Exception 1223 into Register's own catch and
                // returns false.
                bool ok = HelperTask.Register(HelperTask.ExeForThisCopy());
                if (ok) HelperTask.EnsureRunning();     // and start it now, not at the next logon
                HelperTaskState state = HelperTask.Query().State;
                Dispatcher.UIThread.Post(() => SettingsWindow.Open?.UseHelperState(state));
            }
            finally { Waiting(ControlId.Helper, false); }
        });
    }

    /// <summary>Set or clear a row's waiting mark, from any thread. Posted, because it repaints a
    /// window, and a finally that ran on the pool would otherwise touch it off the UI thread.
    /// </summary>
    private static void Waiting(ControlId id, bool waiting) =>
        Dispatcher.UIThread.Post(() => SettingsWindow.Open?.MarkWaiting(id, waiting));

    void ISettingsHost.PickFolder() => _ = PickFolderAsync();

    void ISettingsHost.InstallCapability(Capability c)
    {
        // A second click here re-issues a fetch of hundreds of megabytes, which then collides with
        // the first one's .part file on a FileShare.None handle - so the row says what it is doing
        // and stops answering until it is done.
        Waiting(ControlId.Capability, true);
        _ = InstallAsync(c).ContinueWith(
            _ => Waiting(ControlId.Capability, false), TaskScheduler.Default);
    }

    void ISettingsHost.RemoveAddOn(Capability addOn, bool forget) => _ = RemoveAddOnAsync(addOn, forget);

    /// <summary>
    /// Remove an add-on: tell the reader first so it lets the model go, delete the files (keeping
    /// any another add-on needs), drop it from the off list, and - when asked - re-read what it
    /// found so its findings go too. Where removing deletes nothing (Meaning under Speech) it is
    /// turned off instead, which is what the Remove question said it would do.
    ///
    /// <para>A file something still holds is retried for half a minute and then left on a list the
    /// next start sweeps. Nothing here may fail loudly: the worst case is space freed later.</para>
    /// </summary>
    private async Task RemoveAddOnAsync(Capability addOn, bool forget)
    {
        try
        {
            string dir = ModelStore.Dir;
            CapabilitySet installed = CapabilitySet.Installed(dir);
            if (!installed.Has(addOn)) return;

            if (AddOns.OnlyTurnsOff(addOn, installed))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!SettingsModel.IsOff(addOn, _config)) ApplyConfig(SettingsModel.ToggleAddOn(_config, addOn));
                });
                if (forget) await OnContentLoopAsync(db => AddOns.QueueForgetting(db, addOn)).ConfigureAwait(false);
                Log.Info("models", $"{Capabilities.Title(addOn)} was turned off rather than removed: another add-on needs its files");
                return;
            }

            IReadOnlySet<Capability> gone = AddOns.RemovedWith(addOn, installed);
            IReadOnlyList<string> files = AddOns.FilesToDelete(addOn, installed);
            long at = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // The reader first: it reads the off list before every file, lets a model go the moment
            // its add-on leaves that list's complement, and a file it is holding cannot be deleted.
            string offWithGone = AddOns.Format(AddOns.Off(_config).Concat(gone));
            await OnContentLoopAsync(db =>
            {
                foreach (Capability g in gone) AddOns.NoteAway(db, g, at);
                db.Set(AddOns.OffKey, offWithGone);
                _indexerOff = offWithGone;
                return 0;
            }).ConfigureAwait(false);

            var left = new List<string>(files);
            for (int attempt = 0; attempt < 30 && left.Count > 0; attempt++)
            {
                left.RemoveAll(f => AddOns.TryDelete(dir, f));
                if (left.Count > 0) await Task.Delay(1000).ConfigureAwait(false);
            }
            if (left.Count > 0)
            {
                string still = string.Join("|", left);
                await OnContentLoopAsync(db => { db.Set(AddOns.LeftoverKey, still); return 0; }).ConfigureAwait(false);
                Log.Warn("models", $"{left.Count.ToString(CultureInfo.InvariantCulture)} model file(s) are still in use; " +
                                   "they will be deleted the next time Findra starts");
            }

            // Gone from the off list too: an add-on that is not installed is neither on nor off.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Config next = _config with
                {
                    AddOnsOff = [.. AddOns.Off(_config).Where(x => !gone.Contains(x)).Select(x => x.ToString())],
                };
                if (next != _config) ApplyConfig(next);
            });

            if (forget)
                await OnContentLoopAsync(db => gone.Sum(g => AddOns.QueueForgetting(db, g))).ConfigureAwait(false);

            _installed = CapabilitySet.Installed(dir);
            Log.Info("models", $"removed {string.Join(", ", gone.Select(Capabilities.Title))}: " +
                               $"{(files.Count - left.Count).ToString(CultureInfo.InvariantCulture)} file(s) deleted" +
                               (forget ? ", and what it found is being dropped" : ", and what it found is kept"));
        }
        catch (Exception ex)
        {
            Log.Error("models", $"removing {Capabilities.Title(addOn)} did not finish", ex);
        }
        finally
        {
            CapabilitySet now = CapabilitySet.Installed(ModelStore.Dir);
            Dispatcher.UIThread.Post(() => SettingsWindow.Open?.RemovingDone(now));
        }
    }

    // The same window the tray opens: one place to ask, one place the answer and Update now are.
    void ISettingsHost.CheckNow() => OpenUpdateWindow();

    void ISettingsHost.RecentreCapsule()
    {
        // The config write has already happened in the model; this is the half the person sees.
        // Close the capsule and create it again: CreateCapsule reads _config, whose CapsuleX and
        // CapsuleY are now null, and CapsulePlacement puts a capsule with no saved position back
        // on the primary monitor. Without this the window stays exactly where it was - which, for
        // the one control whose entire purpose is recovering a capsule that cannot be seen, is
        // the same defect as not handling the click at all.
        CloseCapsule();
        if (_config.ShowCapsule)
        {
            Stage("capsule", CreateCapsule);
            Log.Info("app", "the capsule was brought back to the primary monitor");
        }
        else
        {
            Log.Info("app", "the capsule's saved position was cleared; it opens on the primary " +
                            "monitor when it is turned back on");
        }
    }

    /// <summary>
    /// Begin reading inside files NOW, rather than at the next turn of the content loop.
    ///
    /// <para>The model has already written <c>IndexContent</c>; this is the half in front of the
    /// person who pressed it. The child is started, never stopped, by this: it watches this
    /// process's id and dies with it, which is the whole of "indexing stops when Findra quits".
    /// </para>
    ///
    /// <para>Posted to the flow that owns the writer connection, because <c>ContentDb.Claim</c> is
    /// a thread-id detector rather than a lock and a settings click arrives on the interface
    /// thread. A session with no content loop yet answers 0 and logs it - the loop's own pump
    /// starts the child a second later off the configuration this click has already saved.</para>
    /// </summary>
    void ISettingsHost.OpenLogs()
    {
        // Through Paths.Ensure, so a machine that has somehow never written a line opens an empty
        // folder rather than an Explorer error about a path that does not exist. Opening the
        // folder rather than today's file is the point: "it stopped working last night" is
        // answered by yesterday's.
        try { Process.Start(new ProcessStartInfo(Log.Dir) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("settings", "could not open the log folder: " + ex.Message); }
    }

    /// <summary>
    /// The machine report, to the clipboard through the settings window it was pressed in. Read
    /// off the interface thread: listing the graphics adapters and the model files is quick, but it
    /// is disk and driver work, and none of it belongs on the thread that paints.
    /// </summary>
    void ISettingsHost.CopyReport()
    {
        Config config = _config;
        SettingsWindow? window = SettingsWindow.Open;
        _ = Task.Run(async () =>
        {
            try
            {
                string text = Diagnostics.MachineReport.Compose(Diagnostics.MachineReport.Gather(config));
                var clip = await Dispatcher.UIThread.InvokeAsync(() => window is null ? null : TopLevel.GetTopLevel(window)?.Clipboard);
                if (clip is null) { Log.Warn("settings", "the machine report could not be copied: no clipboard"); return; }
                var data = new Avalonia.Input.DataTransfer();
                data.Add(Avalonia.Input.DataTransferItem.Create(Avalonia.Input.DataFormat.Text, text));
                await clip.SetDataAsync(data);
                Log.Info("settings", "copied the machine report");
            }
            catch (Exception ex) { Log.Warn("settings", "the machine report could not be copied: " + ex.Message); }
        });
    }

    void ISettingsHost.OpenCodecStore(string productId)
    {
        // The Store app first, because that is where the install happens; the web listing when it
        // will not open, which is the machine where the Store has been removed.
        try { Process.Start(new ProcessStartInfo(VideoCodecStore.LinkFor(productId)) { UseShellExecute = true }); }
        catch (Exception first)
        {
            Log.Warn("settings", "the Store would not open for a codec: " + first.Message);
            try { Process.Start(new ProcessStartInfo(VideoCodecStore.PageFor(productId)) { UseShellExecute = true }); }
            catch (Exception second) { Log.Warn("settings", "nor would the page: " + second.Message); }
        }
    }

    void ISettingsHost.StartIndexing()
    {
        Log.Info("index", "reading inside files was started from settings");
        // A person saying "now" outranks the welcome screen's hold, whether or not that screen was
        // ever answered - somebody who chose "Later" and changed their mind two minutes later ends
        // up here, and a hold nothing could clear would make this the dead button all over again.
        _holdReading = false;
        Waiting(ControlId.StartIndexing, true);
        Task<int> asked = OnContentLoopAsync(db =>
        {
            // The same two rows the pump writes, so nothing waits a second to agree with the
            // setting, and the same EnsureRunning - there is one way to start this child.
            db.Set("index:paused", "0");
            _indexerPaused = "0";

            IndexerHost? host = _indexer;
            if (host is null)
            {
                Log.Warn("index", "the content index is not open in this session, so nothing " +
                                  "will be read inside files until Findra is started again");
                return 0;
            }

            host.EnsureRunning();
            // The request and its outcome, in that order and both in the log. A button that
            // writes a setting and reports nothing about the thing it asked for is how a child
            // that never started went unnoticed through a whole session.
            Log.Info("index", host.Running
                ? "the indexer is running"
                : "the indexer did not start; it is waiting out the backoff after an earlier exit");
            return 1;
        });

        // Observed rather than discarded. This is posted to another flow, so a fault or a
        // shutdown mid-request is otherwise an unobserved task exception nobody ever sees.
        _ = asked.ContinueWith(t =>
        {
            if (t.Exception is { } failed)
                Log.Error("index", "starting to read inside files did not reach the content index",
                          failed.GetBaseException());
            else if (t.IsCanceled)
                Log.Warn("index", "starting to read inside files was cut short by Findra closing");

            // Cleared whichever way it went, including the cancelled one: a row left saying
            // "Starting..." for the rest of the session is worse than one that never said it.
            Waiting(ControlId.StartIndexing, false);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The system folder dialog, deliberately: spec §12 accepts that these two surfaces
    /// are hand-drawn and mitigates it by calling the operating system's own picker where one
    /// exists.</summary>
    private async Task PickFolderAsync()
    {
        try
        {
            if (SettingsWindow.Open is not { } window) return;
            IReadOnlyList<IStorageFolder> picked = await window.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = "A folder Findra will not look inside", AllowMultiple = false });
            if (picked.Count == 0) return;

            string? path = picked[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            window.AddExclusion(path);
            Log.Info("settings", "a folder was added to the list Findra will not open");
        }
        catch (Exception ex) { Log.Warn("settings", "the folder picker failed: " + ex.Message); }
    }

    /// <summary>How often a download says where it has got to. It is a log line, not a progress
    /// bar - the settings window has no room for one, and the row it came from turns into
    /// "installed" when the files land.</summary>
    private static readonly TimeSpan DownloadProgressEvery = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Fetch what a capability needs, and tell the window when it is there.
    ///
    /// <para>The same controller the first-run screen uses, deliberately. This was written
    /// against <c>ModelDownloader.GetAllAsync</c> before <c>FirstRunDownloads</c> existed, and the
    /// two behaved differently in the two ways that matter: a fetch that threw
    /// escaped as an unobserved exception rather than becoming an outcome, and nothing re-queued
    /// the files the new capability covers until the next launch - which reads, to the person who
    /// just waited for 630 MB, as a download that did not work. One path now, and one policy.
    /// </para>
    ///
    /// <para>The re-queue still cannot happen here: <c>ContentDb.Claim</c> is a thread-id detector
    /// and this runs on the pool while the content loop holds the writer.
    /// <see cref="RequeueWhatArrivedAsync"/> is what posts it onto the loop that owns it.</para>
    /// </summary>
    private async Task InstallAsync(Capability c)
    {
        string dir = ModelStore.Dir;
        IReadOnlyList<Model> need = Capabilities.ModelsFor([c]);
        IReadOnlyList<Model> missing = ModelStore.Missing(need, dir);
        if (missing.Count == 0)
        {
            Log.Info("models", $"{Capabilities.Title(c)} is already on disk; nothing was fetched");
            return;
        }

        Log.Info("models", $"{Capabilities.Title(c)}: fetching {missing.Count.ToString(CultureInfo.InvariantCulture)} " +
                           $"file(s), {Sizes.Human(ModelStore.TotalBytes(missing))}, into {dir}");
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,   // a 1.5 GB file over a slow line is not a hung request
            };
            IReadOnlyList<DownloadOutcome> outcomes = await FirstRunDownloads.RunAsync(
                need, dir, ModelDownloader.Http(http), NoteDownloadProgress,
                RequeueWhatArrivedAsync, _shutdown.Token).ConfigureAwait(false);

            foreach (DownloadOutcome o in outcomes)
                if (!o.Complete)
                    // What arrived is kept in the .part file, so pressing the row again resumes.
                    Log.Warn("models", $"{o.Model.File} did not finish - {o.Problem}; what arrived is kept");

            _installed = CapabilitySet.Installed(dir);
            Log.Info("models", _installed.Has(c)
                ? $"{Capabilities.Title(c)} is installed"
                : $"{Capabilities.Title(c)} is not complete yet; what arrived is kept and the row resumes it");
        }
        catch (OperationCanceledException) { Log.Info("models", "the download stopped when Findra quit; what arrived is kept"); }
        catch (Exception ex) { Log.Error("models", $"{Capabilities.Title(c)} could not be fetched", ex); }
        finally
        {
            CapabilitySet installed = _installed;
            Dispatcher.UIThread.Post(() => SettingsWindow.Open?.UseInstalled(installed));
        }
    }

    private static void NoteDownloadProgress(DownloadProgress p) =>
        Log.Repeat("models|fetch|" + p.File, DownloadProgressEvery, "INFO ", "models",
            $"{p.File}: {Sizes.Human(p.Got)} of {(p.Total > 0 ? Sizes.Human(p.Total) : "?")}");

    // ---- the update check ------------------------------------------------------------------------

    /// <summary>The check behind both the daily background run (<paramref name="manual"/> false:
    /// the 24 hour gate and the switch hold) and the update window (true: they do not). Either
    /// way what it found is remembered, the tooltip and Settings' About row follow it, and nothing
    /// else is opened: only the window shows an answer, and only a person opens the window.</summary>
    private async Task<UpdateResult> RunUpdateCheck(bool manual, CancellationToken ct)
    {
        try
        {
            UpdateResult result = await UpdateCheck.CheckAsync(
                _config,
                c => UpdateCheck.FetchLatestAsync(Http, Log.Version, _config.InstallSource,
                                                  System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture, c),
                DateTime.UtcNow, ct, manual).ConfigureAwait(false);

            // Called off - the window closed mid-check, or Findra is quitting - is not "could not
            // reach GitHub", and About must not say it was.
            if (result.Cancelled) return result;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // Only the timestamp and the tag are taken back, and both are merged onto the
                // CURRENT config on the UI thread. The config may have moved on since the request
                // started - a capsule dragged, the capsule toggled off - and writing the whole
                // record back would undo it.
                Config merged = _config;
                if (result.Config.LastUpdateCheck != merged.LastUpdateCheck)
                    merged = merged with { LastUpdateCheck = result.Config.LastUpdateCheck };

                bool answered = result.State is UpdateState.Current or UpdateState.Available;
                if (answered && !string.IsNullOrWhiteSpace(result.Latest) &&
                    result.Latest != merged.LatestKnownVersion)
                    merged = merged with { LatestKnownVersion = result.Latest };

                if (!ReferenceEquals(merged, _config))
                {
                    _config = merged;
                    _config.Save();
                }

                // A not-due or failed check carries no tag, and must not erase what the last
                // successful one found - remembering it is the whole point of writing it down.
                if (answered)
                {
                    _update = result.State;
                    _latest = result.Latest;
                }

                SettingsWindow.Open?.NoteUpdate(result.State, result.Latest);
                RefreshTooltip();
                if (result.Advice is { } advice) Log.Info("startup", advice);
            });
            return result;
        }
        catch (Exception ex)
        {
            Log.Warn("startup", "the update check could not run: " + ex.Message);
            return new UpdateResult(UpdateState.Unknown, null, null, _config);
        }
    }

    // ---- the update window -----------------------------------------------------------------------

    /// <summary>Open the update window, or bring the open one forward. A second window would be a
    /// second check and possibly a second download of the same file.</summary>
    private void OpenUpdateWindow()
    {
        if (TheWelcomeScreenIsInTheWay()) return;
        if (UpdateWindow.Open is { } open) { open.Activate(); return; }
        try
        {
            UpdateWindow? window = null;
            var session = new UpdateSession(
                UpdateFlow.Start(Log.Version, _config.InstallSource),
                check: async ct =>
                {
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
                    return await RunUpdateCheck(manual: true, both.Token).ConfigureAwait(false);
                },
                download: (asset, progress, ct) =>
                    UpdateDownload.GetAsync(DownloadHttp, asset, Paths.Updates, Log.Version, progress, ct),
                // No time limit on the installer: the person may take their time over the permission
                // prompt, and killing the installer under it would be worse than waiting.
                runInstaller: (path, asset, ct) =>
                    UpdateHandoff.RunInstallerAsync(path, asset, UpdateHandoff.Real(Timeout.InfiniteTimeSpan), ct),
                runWinget: ct => UpdateHandoff.RunWingetAsync(UpdateHandoff.Real(UpdateHandoff.WingetLimit), ct),
                openReleases: OpenReleasesPage,
                show: v => window?.ShowView(v),
                close: () => window?.Close(),
                post: a => Dispatcher.UIThread.Post(a),
                openStore: OpenStorePage);
            window = new UpdateWindow(session, _palette);
            window.Show();
            session.Begin();
        }
        catch (Exception ex) { Log.Error("app", "the update window could not open", ex); }
    }

    /// <summary>Findra's own page in the Store app, which carries the Update button when the Store
    /// has one waiting.</summary>
    private static void OpenStorePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(StoreListing.PageUri) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("update", "could not open the Store page: " + ex.Message); }
    }

    private static void OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/blakazulu/findra/releases/latest") { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("update", "could not open the releases page: " + ex.Message); }
    }
}
