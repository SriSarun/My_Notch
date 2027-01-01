namespace MyNotch;

/// <summary>
/// Offline-first Dino runner game rendered and played entirely inside MyNotch.
/// - All art (the human runner, cacti, pterodactyls, clouds, parallax layers, ground) is drawn
///   with WPF vectors into a DrawingGroup; no image files, remote assets or network requests.
/// - All audio is synthesised locally into in-memory PCM streams (no file or URL deps).
/// - HI score persists atomically in %APPDATA%\MyNotch\dino.json and never needs the network.
/// - The loop runs off CompositionTarget.Rendering (one tick per frame), clamps delta-time and
///   only advances while the Game tab is visible and unpaused.
/// </summary>
public partial class MainWindow
{
    // ---------- Dino game constants ----------
    const double DinoGameWidth = 642;      // logical fallback width (before layout measures the card)
    const double DinoGameHeight = 190;
    double _dinoWidth = DinoGameWidth;      // live playfield width: fills the Dino card edge to edge
    const double DinoGroundY = 166;        // feet / ground contact line
    const double DinoPlayerX = 58;         // left edge of the player's logical box
    const double DinoPlayerWidth = 44;
    const double DinoPlayerHeight = 54;    // standing box height (head to feet)
    const double DinoDuckHeight = 30;      // slide box height
    const double DinoGravity = 2700;
    const double DinoJumpVelocity = -675;
    const double DinoMaxSpeed = 720;
    const double DinoStartSpeed = 320;
    const double DinoSpeedRamp = 0.0002;
    const double DinoHoldDuckFallSpeed = 1450; // fast-fall so ducking mid-air lands before a bird
    // Strictly clamped delta-time (<= 0.033s) with fixed-timestep accumulator keeps jumps crisp,
    // consistent and immune to lag spikes, GC pauses, or tunnelling.
    const double DinoMaxDeltaSeconds = 0.033;
    const double DinoFixedStep = 1.0 / 120.0;
    const int DinoMaxSubSteps = 4;
    const double DinoSlotW = 10;           // 1 px of ground scroll == 10 points of score

    // ---------- Dino game state ----------
    bool _dinoInitialized;
    bool _dinoPaused;      // manually paused, or auto-paused by leaving the tab / minimising
    bool _dinoStarted;     // first jump/space starts the run; otherwise idle loop
    bool _dinoGameOver;
    double _dinoTime;
    double _dinoSpeed = DinoStartSpeed;
    double _dinoDistance;
    int _dinoScore;
    int _dinoHiScore;
    bool _dinoNewHi;
    bool _dinoMuted;       // game SFX muted (persisted in dino.json)
    double _dinoPlayerY;   // top of the standing hitbox (ground-relative)
    double _dinoVelocityY;
    bool _dinoJumped;      // currently in a jump
    bool _dinoDucking;
    double _dinoDuckBlend; // 0 = standing, 1 = ducking
    double _dinoRunFrame;  // timer for the run-cycle animation
    bool _dinoBlink;       // idle eye blink
    double _dinoBlinkTimer;
    double _dinoCrashAge;  // seconds since the KO; drives the KO pose fade
    double _dinoShake;     // crash shake strength (decays)
    enum DinoBiome
    {
        Night,
        Morning,
        Evening,
        Mountain,
        Village,
        Desert,
        City
    }

    readonly record struct DinoBiomePalette(
        string Name,
        Color SkyTop, Color SkyBot,
        Color GlowColor, byte GlowAlpha, double GlowY,
        Color FarHill, Color NearHill, Color HillEdge,
        Color CloudTop, Color CloudBot,
        Color GroundTop, Color GroundBot,
        Color RoadLine, Color RoadHi, Color Pebble,
        double StarAlpha, double SunAlpha, bool IsLight);

    static readonly DinoBiomePalette[] DinoBiomes =
    {
        // Night
        new("NIGHT",
            Color.FromRgb(13, 14, 17), Color.FromRgb(23, 25, 34),
            Color.FromRgb(138, 154, 192), 26, 46,
            Color.FromRgb(21, 24, 32), Color.FromRgb(30, 33, 42), Color.FromRgb(52, 57, 72),
            Color.FromRgb(52, 56, 68), Color.FromRgb(34, 37, 46),
            Color.FromRgb(21, 23, 29), Color.FromRgb(13, 14, 17),
            Color.FromRgb(95, 100, 112), Color.FromRgb(138, 143, 156), Color.FromRgb(54, 59, 71),
            1.0, 0.0, false),
        // Morning
        new("MORNING",
            Color.FromRgb(42, 74, 112), Color.FromRgb(198, 168, 134),
            Color.FromRgb(255, 224, 150), 95, 62,
            Color.FromRgb(92, 116, 138), Color.FromRgb(64, 96, 76), Color.FromRgb(112, 148, 116),
            Color.FromRgb(228, 224, 218), Color.FromRgb(176, 176, 184),
            Color.FromRgb(68, 60, 52), Color.FromRgb(34, 30, 26),
            Color.FromRgb(166, 154, 138), Color.FromRgb(220, 206, 186), Color.FromRgb(112, 100, 88),
            0.0, 1.0, false),
        // Evening (Sunset)
        new("EVENING",
            Color.FromRgb(44, 28, 56), Color.FromRgb(194, 102, 68),
            Color.FromRgb(255, 156, 86), 115, 92,
            Color.FromRgb(76, 46, 68), Color.FromRgb(46, 32, 48), Color.FromRgb(142, 84, 72),
            Color.FromRgb(196, 128, 108), Color.FromRgb(98, 64, 78),
            Color.FromRgb(44, 32, 34), Color.FromRgb(22, 16, 19),
            Color.FromRgb(148, 108, 98), Color.FromRgb(210, 154, 126), Color.FromRgb(96, 70, 68),
            0.35, 1.0, false),
        // Mountain Road
        new("MOUNTAIN ROAD",
            Color.FromRgb(30, 44, 66), Color.FromRgb(96, 122, 148),
            Color.FromRgb(198, 220, 245), 48, 50,
            Color.FromRgb(56, 72, 92), Color.FromRgb(40, 52, 66), Color.FromRgb(148, 168, 188),
            Color.FromRgb(164, 178, 194), Color.FromRgb(96, 112, 132),
            Color.FromRgb(42, 46, 54), Color.FromRgb(22, 24, 30),
            Color.FromRgb(126, 134, 146), Color.FromRgb(180, 190, 202), Color.FromRgb(76, 82, 94),
            0.2, 0.35, false),
        // Village Road
        new("VILLAGE ROAD",
            Color.FromRgb(46, 84, 110), Color.FromRgb(152, 172, 142),
            Color.FromRgb(255, 232, 170), 75, 56,
            Color.FromRgb(72, 102, 86), Color.FromRgb(52, 84, 58), Color.FromRgb(98, 136, 92),
            Color.FromRgb(212, 218, 210), Color.FromRgb(146, 160, 152),
            Color.FromRgb(78, 60, 42), Color.FromRgb(42, 32, 24),
            Color.FromRgb(156, 132, 102), Color.FromRgb(198, 172, 136), Color.FromRgb(112, 90, 68),
            0.0, 0.85, false),
        // Desert (Palaivanam)
        new("DESERT",
            Color.FromRgb(78, 62, 54), Color.FromRgb(196, 142, 88),
            Color.FromRgb(255, 208, 128), 95, 58,
            Color.FromRgb(148, 104, 68), Color.FromRgb(116, 78, 50), Color.FromRgb(208, 162, 110),
            Color.FromRgb(224, 192, 154), Color.FromRgb(168, 132, 98),
            Color.FromRgb(110, 78, 50), Color.FromRgb(56, 40, 26),
            Color.FromRgb(186, 148, 104), Color.FromRgb(230, 192, 140), Color.FromRgb(146, 110, 74),
            0.0, 1.0, false),
        // City
        new("CITY",
            Color.FromRgb(18, 22, 38), Color.FromRgb(46, 46, 74),
            Color.FromRgb(142, 162, 220), 34, 48,
            Color.FromRgb(26, 30, 48), Color.FromRgb(20, 23, 36), Color.FromRgb(72, 78, 104),
            Color.FromRgb(64, 66, 88), Color.FromRgb(38, 40, 56),
            Color.FromRgb(28, 30, 36), Color.FromRgb(15, 16, 20),
            Color.FromRgb(112, 118, 132), Color.FromRgb(168, 174, 190), Color.FromRgb(196, 176, 102),
            0.7, 0.0, false)
    };

    DinoBiome _dinoFromBiome = DinoBiome.Night;
    DinoBiome _dinoToBiome = DinoBiome.Night;
    double _dinoBiomeBlend = 1.0;        // 1.0 = fully settled on _dinoToBiome
    double _dinoBiomeHoldTimer = 18.0;   // seconds until next smooth transition
    const double DinoBiomeTransitionSeconds = 3.8;
    double _dinoRunDustTimer;
    double _dinoScaleX = 1.0;
    double _dinoScaleY = 1.0;
    double _dinoStarTimer = 3.5;
    double _dinoStarX, _dinoStarY, _dinoStarAge, _dinoStarLife;
    int _dinoLastMilestone;
    DateTime _dinoScoreFlashUntilUtc;
    DateTime _dinoImpactFlashUntilUtc;
    readonly List<DinoObstacle> _dinoObstacles = new();
    readonly List<DinoCloud> _dinoClouds = new();
    readonly List<DinoCloud> _dinoFarClouds = new();
    readonly List<DinoDust> _dinoDust = new();
    readonly List<DinoSpark> _dinoSparks = new();
    readonly List<DinoPopup> _dinoPopups = new();
    double _dinoSpawnTimer;
    double _dinoCloudTimer;
    double _dinoFarCloudTimer;
    ulong _dinoRngState;
    DrawingGroup? _dinoSpriteGroup; // cached drawing for the current frame
    long _dinoLastTickTimestamp;
    double _dinoAccumulator;
    int _dinoLastHudScore = -1;
    int _dinoLastHudHi = -1;
    DateTime _dinoFlashUntilUtc;
    DateTime _dinoMessageUntilUtc;

    // Paths inside the Game tab canvas (created in BuildDinoVisual once per window)
    Canvas? _dinoCanvas;
    Image? _dinoImage;
    TextBlock? _dinoScoreText;
    TextBlock? _dinoHiScoreText;
    TextBlock? _dinoHintText;
    TextBlock? _dinoGameOverText;
    TextBlock? _dinoPausedText;
    TextBlock? _dinoReadyText;
    TextBlock? _dinoBestBadge;
    Button? _dinoOverlayButton;

    sealed class DinoObstacle
    {
        public double X;                 // left of the pixel-accurate hitbox
        public double Width;             // hitbox width
        public double Height;            // hitbox height
        public double ArtWidth;          // drawn width (a little wider than the hitbox)
        public double GroundYOffset;     // bird: hitbox bottom relative to the ground (negative = up)
        public double BaseOffset;        // bird: lane centre for the gentle bob
        public bool IsBird;
        public int Variant;
        public bool Counted;
        public double WingPhase;
        public double FlapSpeed;
        public double BobPhase;
    }

    sealed class DinoCloud
    {
        public double X;
        public double Y;
        public double Scale;
        public double Speed;
    }

    sealed class DinoDust
    {
        public double X;
        public double Y;
        public double Age;
        public double Life;
        public double Vx;
        public double Vy;
    }

    sealed class DinoSpark
    {
        public double X;
        public double Y;
        public double Vx;
        public double Vy;
        public double Age;
        public double Life;
        public double Size;
        public Color Color;
    }

    sealed class DinoPopup
    {
        public string Text = "";
        public double X;
        public double Y;
        public double Age;
        public double Life;
        public Color Color;
    }

    // =====================================================
    // Offline-safe persistence (atomic write to %APPDATA%\MyNotch\dino.json)
    // =====================================================
    static string DinoSaveDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyNotch");
    static string DinoSavePath => Path.Combine(DinoSaveDirectory, "dino.json");

    sealed class DinoSaveData
    {
        public int HiScore { get; set; }
        public int TotalRuns { get; set; }
        public bool Muted { get; set; }
        public DateTime? LastPlayedUtc { get; set; }
    }

    /// <summary>
    /// Reads the persisted HI score and mute state. Any missing/corrupt/unreadable file (including
    /// when the app is fully offline or AppData is momentarily locked) safely falls back to defaults.
    /// </summary>
    static DinoSaveData LoadDinoSave()
    {
        try
        {
            if (!File.Exists(DinoSavePath)) return new DinoSaveData();
            var data = JsonSerializer.Deserialize<DinoSaveData>(File.ReadAllText(DinoSavePath));
            if (data == null) return new DinoSaveData();
            data.HiScore = Math.Max(0, data.HiScore);
            return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or NotSupportedException)
        {
            Trace.TraceError($"Dino save load failed: {ex}");
            return new DinoSaveData();
        }
    }

    /// <summary>
    /// Writes HI score (and the persisted mute flag) with the same atomic tmp + File.Replace/Move
    /// rotation used by settings.json (with brief retry for antivirus/indexer sharing violations).
    /// Purely local — no network.
    /// </summary>
    static void SaveDinoSave(int hiScore, bool muted)
    {
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(DinoSaveDirectory);
            var data = new DinoSaveData { HiScore = Math.Max(0, hiScore), Muted = muted, LastPlayedUtc = DateTime.UtcNow };
            temporaryPath = Path.Combine(DinoSaveDirectory, $"dino.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(data));
            try
            {
                if (File.Exists(DinoSavePath)) File.Replace(temporaryPath, DinoSavePath, null);
                else File.Move(temporaryPath, DinoSavePath);
            }
            catch (IOException)
            {
                bool replaced = false;
                for (int attempt = 0; attempt < 5 && !replaced; attempt++)
                {
                    Thread.Sleep(60 + attempt * 40);
                    try
                    {
                        if (File.Exists(DinoSavePath)) File.Replace(temporaryPath, DinoSavePath, null);
                        else File.Move(temporaryPath, DinoSavePath);
                        replaced = true;
                    }
                    catch (IOException) when (attempt < 4) { }
                }
            }
            temporaryPath = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or NotSupportedException)
        {
            Trace.TraceError($"Dino save failed: {ex}");
        }
        finally
        {
            if (temporaryPath != null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceError($"Dino temp-file cleanup failed: {ex}");
                }
            }
        }
    }

    /// <summary>Persists HI score + mute flag atomically to dino.json (local only, no network).</summary>
    void PersistDinoSave() => SaveDinoSave(_dinoHiScore, _dinoMuted);

    // =====================================================
    // Init / lifecycle
    // =====================================================
    void InitializeDino()
    {
        if (_dinoInitialized) return;
        _dinoInitialized = true;
        var saved = LoadDinoSave();
        _dinoHiScore = saved.HiScore;
        _dinoMuted = saved.Muted;
        BuildDinoVisual();
        ResetDinoRound(startImmediately: false);
        RenderDinoFrame();
    }

    void ResetDinoRound(bool startImmediately, bool keepHi = true)
    {
        _dinoRngState = (ulong)Environment.TickCount64 ^ 0x9E3779B97F4A7C15UL;
        if (_dinoRngState == 0) _dinoRngState = 0xD1B54A32D192ED03UL;
        _dinoObstacles.Clear();
        _dinoClouds.Clear();
        _dinoFarClouds.Clear();
        _dinoDust.Clear();
        _dinoSparks.Clear();
        _dinoPopups.Clear();
        _dinoTime = 0;
        _dinoSpeed = DinoStartSpeed;
        _dinoDistance = 0;
        _dinoScore = 0;
        _dinoNewHi = false;
        _dinoGameOver = false;
        _dinoJumped = false;
        _dinoDucking = false;
        _dinoDuckBlend = 0;
        _dinoVelocityY = 0;
        _dinoPlayerY = DinoGroundY - DinoPlayerHeight;
        _dinoSpawnTimer = startImmediately ? 0.85 : 1.1;
        _dinoCloudTimer = 0.4;
        _dinoFarCloudTimer = 1.2;
        _dinoRunFrame = 0;
        _dinoBlink = false;
        _dinoBlinkTimer = 0;
        _dinoCrashAge = 0;
        _dinoShake = 0;
        _dinoStarted = startImmediately;
        _dinoPaused = false;
        _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
        _dinoAccumulator = 0;
        _dinoLastHudScore = -1;
        _dinoLastHudHi = -1;
        _dinoRunDustTimer = 0;
        _dinoScaleX = 1.0;
        _dinoScaleY = 1.0;
        _dinoStarTimer = 3.0 + NextDinoRand(3.0);
        _dinoStarLife = 0;
        _dinoLastMilestone = 0;
        _dinoScoreFlashUntilUtc = default;
        _dinoImpactFlashUntilUtc = default;
        // Start on a random biome/time-of-day (not always Night) and hold smoothly before shifting.
        var startBiome = (DinoBiome)(int)NextDinoRand(DinoBiomes.Length);
        _dinoFromBiome = startBiome;
        _dinoToBiome = startBiome;
        _dinoBiomeBlend = 1.0;
        _dinoBiomeHoldTimer = 16.0 + NextDinoRand(9.0);
        SeedDinoClouds();
        if (!keepHi)
        {
            var saved = LoadDinoSave();
            _dinoHiScore = saved.HiScore;
            _dinoMuted = saved.Muted;
        }
        UpdateDinoHud();
        RenderDinoFrame();
    }

    void SeedDinoClouds()
    {
        // A couple of clouds already in the sky so the first frame is not empty.
        for (int i = 0; i < 3; i++)
        {
            _dinoClouds.Add(new DinoCloud
            {
                X = 120 + i * 210 + NextDinoRand(90),
                Y = 22 + NextDinoRand(52),
                Scale = 0.8 + NextDinoRand(0.5),
                Speed = 14 + NextDinoRand(18)
            });
        }
        for (int i = 0; i < 5; i++)
        {
            _dinoFarClouds.Add(new DinoCloud
            {
                X = 40 + i * 160 + NextDinoRand(80),
                Y = 14 + NextDinoRand(40),
                Scale = 0.45 + NextDinoRand(0.35),
                Speed = 6 + NextDinoRand(8)
            });
        }
    }

    double NextDinoRand(double max)
    {
        // xorshift64* — local, deterministic-ish, zero dependencies.
        ulong x = _dinoRngState;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _dinoRngState = x;
        ulong r = x * 2685821657736338717UL;
        return (r >> 11) * (1.0 / 9007199254740992.0) * max;
    }

    /// <summary>Called by ShowTab when the Game tab becomes active/inactive.</summary>
    void OnDinoTabShown(bool active)
    {
        InitializeDino();
        if (active)
        {
            _dinoPaused = false;
            _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
            _dinoAccumulator = 0;
            // Explicit start gate: opening the tab — after a close/hide/reopen or a mode
            // switch — NEVER resumes or re-shows a previous GAME OVER screen. Every entry
            // lands on a clean READY / IDLE board (runner + ground + Start button).
            if (_dinoNewHi) PersistDinoSave();
            ResetDinoRound(startImmediately: false, keepHi: true);
            UpdateDinoHud();
            BuildDinoVisual();
            RenderDinoFrame();
            DinoGameSurface?.Focus();
        }
        else
        {
            // Freeze the simulation while another tab is showing so Space/Up/Down never
            // leak into the game and the loop is strictly scoped to the Game tab.
            if (!_dinoPaused) _dinoPaused = true;
            _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
            _dinoAccumulator = 0;
            _dinoDucking = false;
            UpdateDinoHud();
        }
    }

    /// <summary>Window lost activation — pause a run in progress (shown as the PAUSED overlay).</summary>
    void OnDinoWindowDeactivated()
    {
        if (!_dinoInitialized || !DinoTabActive) return;
        if (_dinoStarted && !_dinoGameOver && !_dinoPaused)
        {
            _dinoPaused = true;
            _dinoDucking = false;
            _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
            _dinoAccumulator = 0;
            UpdateDinoHud();
        }
    }

    /// <summary>Minimised (desktop-window mode) — pause a run in progress; restoring lands on READY.</summary>
    void OnDinoWindowStateChanged()
    {
        if (!_dinoInitialized) return;
        if (WindowState == WindowState.Minimized)
        {
            if (_cur == DinoTabIndex) ResetDinoToReady();
        }
        else if (_dinoStarted && !_dinoGameOver && !_dinoPaused)
        {
            _dinoPaused = true;
            _dinoDucking = false;
            _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
            _dinoAccumulator = 0;
            UpdateDinoHud();
        }
    }

    void StopDinoWork()
    {
        _dinoPaused = true;
    }

    /// <summary>
    /// Called when the notch is collapsed/hidden while the Game tab was showing. Drops the
    /// session back to READY so the next reopen shows a clean board with Start (never a stale
    /// GAME OVER / paused mid-run screen).
    /// </summary>
    void ResetDinoToReady()
    {
        if (!_dinoInitialized) return;
        if (_dinoNewHi) PersistDinoSave();
        ResetDinoRound(startImmediately: false, keepHi: true);
    }

    // =====================================================
    // Header actions: Start / Pause-Resume / New Game / Restart
    // =====================================================
    /// <summary>Start: the explicit gate — kicks off a fresh run from READY/IDLE.</summary>
    void DinoStart_Click(object sender, RoutedEventArgs e) => BeginDinoRunFromGate();

    /// <summary>Mute / unmute only the game's own SFX; the flag persists in dino.json.</summary>
    void DinoMute_Click(object sender, RoutedEventArgs e)
    {
        InitializeDino();
        _dinoMuted = !_dinoMuted;
        PersistDinoSave();
        UpdateDinoHud();
        DinoGameSurface?.Focus();
    }

    void DinoPause_Click(object sender, RoutedEventArgs e)
    {
        ToggleDinoPause();
        DinoGameSurface?.Focus();
    }

    /// <summary>New Game: wipe the run (obstacles, speed, score) but keep the HI score.</summary>
    void DinoNewGame_Click(object sender, RoutedEventArgs e)
    {
        InitializeDino();
        if (_dinoNewHi) PersistDinoSave();
        ResetDinoRound(startImmediately: true, keepHi: true);
        AutoPinForDinoRun();
        DinoGameSurface?.Focus();
    }

    /// <summary>Restart: restart the run and reload the HI score from disk.</summary>
    void DinoRestart_Click(object sender, RoutedEventArgs e) => RestartDinoRun();

    void RestartDinoRun()
    {
        InitializeDino();
        // Persist a record broken during the run being discarded, then reload from disk so
        // the HI label reflects what is actually stored in dino.json.
        if (_dinoNewHi) PersistDinoSave();
        ResetDinoRound(startImmediately: true, keepHi: false);
        AutoPinForDinoRun();
        DinoGameSurface?.Focus();
    }

    /// <summary>
    /// Starts a fresh run from the READY gate (header Start button, overlay Start/Play Again,
    /// or Space/Enter on READY/GAME OVER). Always: clears obstacles, resets score to 00000,
    /// preserves HI, auto-pins the notch for the run and focuses the game canvas.
    /// </summary>
    void BeginDinoRunFromGate()
    {
        InitializeDino();
        if (_dinoNewHi) PersistDinoSave();
        ResetDinoRound(startImmediately: true, keepHi: true);
        AutoPinForDinoRun();
        DinoGameSurface?.Focus();
    }

    /// <summary>While a run is live the notch must stay open — turn the top-bar Pin on.</summary>
    void AutoPinForDinoRun()
    {
        if (IsDesktopMode) return; // the desktop window is always visible
        if (!_pinned) SetPinned(true);
    }

    void ToggleDinoPause()
    {
        InitializeDino();
        // Pause only applies to a run in progress; READY/IDLE and GAME OVER have no pause state.
        if (_dinoGameOver || !_dinoStarted) return;
        _dinoPaused = !_dinoPaused;
        _dinoDucking = false;
        _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
        _dinoAccumulator = 0;
        UpdateDinoHud();
        RenderDinoFrame();
    }

    // =====================================================
    // Input handling (Space/Up = jump, Down = duck, Enter/Space/R = restart, P = pause)
    // =====================================================
    bool DinoTabActive => _dinoInitialized && _cur == DinoTabIndex && (_open || IsDesktopMode)
                          && IsVisible && WindowState != WindowState.Minimized;

    /// <summary>Window-level routing: returns true when the key was consumed by the game.</summary>
    bool DinoGameHandleKeyDown(Key rawKey, bool isRepeat = false)
    {
        if (!DinoTabActive) return false;
        if (Keyboard.FocusedElement is TextBox) return false;
        InitializeDino();
        switch (rawKey)
        {
            case Key.P:
                // Pause only matters during an active run (the READY gate is not "paused").
                if (isRepeat || _dinoGameOver || !_dinoStarted) return true;
                ToggleDinoPause();
                return true;
            case Key.Space:
            case Key.Up:
                if (isRepeat) return true; // ignore auto-repeat: one press = one jump
                if (_dinoGameOver || !_dinoStarted)
                {
                    // Space/Up on Game Over (or at the READY gate) starts a fresh round
                    // immediately — it never jumps before a run exists.
                    BeginDinoRunFromGate();
                    return true;
                }
                if (_dinoPaused)
                {
                    _dinoPaused = false;
                    _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
                    _dinoAccumulator = 0;
                    UpdateDinoHud();
                }
                StartOrJumpDino();
                return true;
            case Key.Enter:
                if (isRepeat) return true;
                if (_dinoGameOver || !_dinoStarted)
                {
                    BeginDinoRunFromGate();
                }
                else if (_dinoPaused)
                {
                    _dinoPaused = false;
                    _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
                    _dinoAccumulator = 0;
                    UpdateDinoHud();
                }
                return true;
            case Key.Down:
                if (_dinoStarted && !_dinoGameOver)
                {
                    if (_dinoPaused)
                    {
                        _dinoPaused = false;
                        _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
                        _dinoAccumulator = 0;
                        UpdateDinoHud();
                    }
                    _dinoDucking = true;
                    return true;
                }
                return false;
            case Key.R:
                if (isRepeat) return true;
                if (_dinoGameOver || !_dinoStarted)
                {
                    BeginDinoRunFromGate();
                }
                return true;
        }
        return false;
    }

    void DinoGame_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // The tunneling event first reaches Notch_PreviewKeyDown (window-level), which routes to
        // the game and marks the event handled. This Border-level handler must not act again on
        // the same key press, or Space would start AND jump (or reset AND jump on GAME OVER).
        if (e.Handled || !DinoTabActive) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (DinoGameHandleKeyDown(key, e.IsRepeat)) e.Handled = true;
    }

    void DinoGame_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Handled || !DinoTabActive) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Down)
        {
            _dinoDucking = false;
            e.Handled = true;
        }
    }

    /// <summary>Window-level routing for key-up: releases duck when leaving the Dino tab too.</summary>
    void DinoGameHandleKeyUp(Key rawKey)
    {
        if (!DinoTabActive) return;
        if (rawKey == Key.Down) _dinoDucking = false;
    }

    void StartOrJumpDino()
    {
        if (_dinoGameOver) return;
        if (!_dinoStarted) _dinoStarted = true;
        // Jump only from the ground (with a small tolerance so a freshly-landed frame still
        // jumps instead of eating the input).
        if (!_dinoJumped && _dinoPlayerY >= DinoGroundY - DinoPlayerHeight - 1.5)
        {
            _dinoJumped = true;
            _dinoDucking = false;
            _dinoVelocityY = DinoJumpVelocity;
            _dinoScaleX = 0.87;
            _dinoScaleY = 1.15;
            PlayDinoSound(DinoSound.Jump);
        }
    }

    // =====================================================
    // Game loop — delta-time clamped, only runs on the active, unpaused Game tab
    // =====================================================
    void UpdateDinoGame()
    {
        // Only the active Game tab while its panel is actually visible runs the simulation.
        // Collapsing the notch (or switching tabs) freezes it — Space/Up/Down then never
        // conflict with other tabs or the collapsed notch.
        if (!DinoTabActive) return;
        long nowTicks = Stopwatch.GetTimestamp();
        if (_dinoLastTickTimestamp == 0)
        {
            _dinoLastTickTimestamp = nowTicks;
            return;
        }
        double delta = (double)(nowTicks - _dinoLastTickTimestamp) / Stopwatch.Frequency;
        _dinoLastTickTimestamp = nowTicks;

        // Strictly clamp delta-time (<= 0.033s) to prevent jump hang/stutter spikes.
        if (delta < 0 || double.IsNaN(delta) || double.IsInfinity(delta)) delta = 0;
        delta = Math.Min(delta, DinoMaxDeltaSeconds);
        if (delta <= 0) return;

        // Keep keyboard focus on the game canvas/panel while a run is active so Space/Up/Enter
        // and Down always reach the game (e.g. after clicking Pause/New Game, which moves WPF
        // focus to the header button). Never steal from a text box.
        if (_dinoStarted && !_dinoGameOver && !_dinoPaused && DinoGameSurface != null
            && !DinoGameSurface.IsKeyboardFocusWithin && Keyboard.FocusedElement is not TextBox)
        {
            DinoGameSurface.Focus();
        }

        if (_dinoPaused)
        {
            // Still settle the crash tumble so the KO pose is complete when paused over it.
            if (_dinoGameOver && _dinoCrashAge < 0.5)
            {
                _dinoCrashAge = Math.Min(0.5, _dinoCrashAge + delta);
                RenderDinoFrame();
            }
            return;
        }

        // Advance ambient visuals even before the run starts (clouds drift, runner idles).
        AdvanceDinoAmbient(delta);

        if (_dinoGameOver)
        {
            _dinoCrashAge = Math.Min(0.5, _dinoCrashAge + delta);
            _dinoShake = Math.Max(0, _dinoShake - delta * 3.2);
            AdvanceDinoDust(delta);
            AdvanceDinoSparks(delta);
            AdvanceDinoPopups(delta);
        }
        else if (_dinoStarted)
        {
            // Fixed-timestep accumulator (120 Hz physics, capped sub-steps per frame) so jumps
            // have an identical apex curve and duration regardless of monitor refresh rate.
            _dinoAccumulator = Math.Min(_dinoAccumulator + delta, DinoFixedStep * DinoMaxSubSteps);
            int executed = 0;
            while (_dinoAccumulator >= DinoFixedStep && executed < DinoMaxSubSteps && _dinoStarted && !_dinoGameOver)
            {
                AdvanceDinoRun(DinoFixedStep);
                _dinoAccumulator -= DinoFixedStep;
                executed++;
            }
        }

        UpdateDinoHud();
        RenderDinoFrame();
    }

    void AdvanceDinoAmbient(double dt)
    {
        _dinoTime += dt;
        _dinoRunFrame += dt;
        _dinoBlinkTimer += dt;
        if (_dinoBlinkTimer > 3.2) { _dinoBlink = !_dinoBlink; _dinoBlinkTimer = 0; }

        AdvanceDinoCloudLayer(_dinoClouds, dt);
        AdvanceDinoCloudLayer(_dinoFarClouds, dt);
        AdvanceDinoSparks(dt);
        AdvanceDinoPopups(dt);

        // Smooth random biome/time-of-day transitions (never abrupt).
        if (_dinoBiomeBlend < 1.0)
        {
            _dinoBiomeBlend = Math.Min(1.0, _dinoBiomeBlend + dt / DinoBiomeTransitionSeconds);
            if (_dinoBiomeBlend >= 1.0) _dinoFromBiome = _dinoToBiome;
        }
        else if (_dinoStarted && !_dinoGameOver)
        {
            _dinoBiomeHoldTimer -= dt;
            if (_dinoBiomeHoldTimer <= 0)
            {
                int currentIdx = (int)_dinoToBiome;
                int nextIdx = (currentIdx + 1 + (int)NextDinoRand(DinoBiomes.Length - 1)) % DinoBiomes.Length;
                _dinoFromBiome = _dinoToBiome;
                _dinoToBiome = (DinoBiome)nextIdx;
                _dinoBiomeBlend = 0.0;
                _dinoBiomeHoldTimer = 18.0 + NextDinoRand(10.0);
            }
        }

        // Occasional calm shooting star in the upper sky.
        if (_dinoStarLife > 0)
        {
            _dinoStarAge += dt;
            if (_dinoStarAge >= _dinoStarLife) _dinoStarLife = 0;
        }
        else
        {
            _dinoStarTimer -= dt;
            if (_dinoStarTimer <= 0)
            {
                _dinoStarTimer = 5.0 + NextDinoRand(6.0);
                _dinoStarX = _dinoWidth * (0.35 + NextDinoRand(0.55));
                _dinoStarY = 14 + NextDinoRand(34);
                _dinoStarAge = 0;
                _dinoStarLife = 0.65 + NextDinoRand(0.25);
            }
        }

        // Smoothly relax squash/stretch back to (1, 1).
        double spring = Math.Min(1.0, dt * 13.0);
        _dinoScaleX += (1.0 - _dinoScaleX) * spring;
        _dinoScaleY += (1.0 - _dinoScaleY) * spring;

        // Spawn new clouds now and then so the sky never runs empty.
        _dinoCloudTimer -= dt;
        if (_dinoCloudTimer <= 0)
        {
            _dinoCloudTimer = 1.6 + NextDinoRand(2.8);
            if (_dinoClouds.Count < 6)
                _dinoClouds.Add(new DinoCloud
                {
                    X = _dinoWidth + 60,
                    Y = 18 + NextDinoRand(56),
                    Scale = 0.75 + NextDinoRand(0.6),
                    Speed = 12 + NextDinoRand(20)
                });
        }
        _dinoFarCloudTimer -= dt;
        if (_dinoFarCloudTimer <= 0)
        {
            _dinoFarCloudTimer = 2.4 + NextDinoRand(3.2);
            if (_dinoFarClouds.Count < 6)
                _dinoFarClouds.Add(new DinoCloud
                {
                    X = _dinoWidth + 40,
                    Y = 10 + NextDinoRand(44),
                    Scale = 0.42 + NextDinoRand(0.34),
                    Speed = 6 + NextDinoRand(8)
                });
        }
    }

    void AdvanceDinoCloudLayer(List<DinoCloud> clouds, double dt)
    {
        // Clouds drift right-to-left, wrapping around.
        for (int i = clouds.Count - 1; i >= 0; i--)
        {
            var c = clouds[i];
            c.X -= (c.Speed + _dinoSpeed * 0.025) * dt;
            if (c.X < -140) clouds.RemoveAt(i);
        }
    }

    void AdvanceDinoRun(double dt)
    {
        // Speed ramps progressively with distance, capped so it stays playable.
        _dinoSpeed = Math.Min(DinoMaxSpeed, DinoStartSpeed + _dinoDistance * DinoSpeedRamp);
        _dinoDistance += _dinoSpeed * dt;
        _dinoScore = (int)(_dinoDistance / DinoSlotW);
        if (_dinoScore > _dinoHiScore)
        {
            _dinoHiScore = _dinoScore;
            _dinoNewHi = true;
        }

        // --- Player physics ---
        double groundTop = DinoGroundY - DinoPlayerHeight;
        if (_dinoJumped)
        {
            double gravity = _dinoVelocityY > 0 ? DinoGravity * 1.15 : DinoGravity;
            if (_dinoDucking) _dinoVelocityY = Math.Min(_dinoVelocityY + gravity * dt, DinoHoldDuckFallSpeed);
            else _dinoVelocityY += gravity * dt;
            _dinoPlayerY += _dinoVelocityY * dt;
            if (_dinoPlayerY >= groundTop)
            {
                _dinoPlayerY = groundTop;
                _dinoVelocityY = 0;
                _dinoJumped = false;
                _dinoScaleX = 1.16;
                _dinoScaleY = 0.85;
                PlayDinoSound(DinoSound.Land);
                SpawnDinoDust();
            }
        }
        else
        {
            _dinoPlayerY = groundTop;
        }
        _dinoDuckBlend = Math.Clamp(_dinoDuckBlend + (_dinoDucking && !_dinoJumped ? dt * 14 : -dt * 14), 0, 1);

        // --- Obstacles ---
        for (int i = _dinoObstacles.Count - 1; i >= 0; i--)
        {
            var o = _dinoObstacles[i];
            o.X -= _dinoSpeed * dt;
            if (o.IsBird)
            {
                o.WingPhase += o.FlapSpeed * dt;
                // Gentle vertical bob so pterodactyls read clearly (2–3 px around their lane).
                o.BobPhase += dt * 2.6;
                o.GroundYOffset = o.BaseOffset + Math.Sin(o.BobPhase) * 2.5;
            }
            if (!o.Counted && o.X + o.Width < DinoPlayerX)
            {
                o.Counted = true;
                PlayDinoSound(DinoSound.Score);
                // Reward close dodges with a crisp micro-popup and warm spark.
                double clearance = o.IsBird ? Math.Abs(_dinoPlayerY - (DinoGroundY + o.GroundYOffset)) : (DinoGroundY - o.Height) - (_dinoPlayerY + DinoPlayerHeight);
                if (clearance > -8 && clearance < 26 && _dinoPopups.Count < 4)
                {
                    _dinoPopups.Add(new DinoPopup
                    {
                        Text = "NICE!",
                        X = DinoPlayerX + DinoPlayerWidth * 0.5,
                        Y = Math.Max(34, _dinoPlayerY - 6),
                        Life = 0.7,
                        Color = Color.FromRgb(240, 179, 90)
                    });
                    SpawnDinoBurst(DinoPlayerX + DinoPlayerWidth * 0.5, _dinoPlayerY + DinoPlayerHeight * 0.5, Color.FromRgb(240, 179, 90), 5);
                }
            }
            if (o.X + o.Width < -60) _dinoObstacles.RemoveAt(i);
        }

        // --- Spawn ---
        _dinoSpawnTimer -= dt;
        if (_dinoSpawnTimer <= 0)
        {
            SpawnDinoObstacle();
            // Gap scales with speed so reaction time stays fair.
            double minGap = 0.56;
            double maxGap = 0.98;
            double t = Math.Clamp((_dinoSpeed - DinoStartSpeed) / (DinoMaxSpeed - DinoStartSpeed), 0, 1);
            double gapSeconds = minGap + (1 - t) * (maxGap - minGap) + NextDinoRand(0.16);
            _dinoSpawnTimer = gapSeconds;
        }

        // --- Score milestones (subtle gold flash + sparkle burst + floating popup every 100 pts) ---
        int milestone = _dinoScore / 100;
        if (milestone > _dinoLastMilestone)
        {
            _dinoLastMilestone = milestone;
            _dinoScoreFlashUntilUtc = DateTime.UtcNow.AddMilliseconds(600);
            _dinoPopups.Add(new DinoPopup
            {
                Text = $"★ {milestone * 100}!",
                X = _dinoWidth * 0.5,
                Y = 58,
                Life = 1.0,
                Color = Color.FromRgb(240, 179, 90)
            });
            SpawnDinoBurst(_dinoWidth - 150, 22, Color.FromRgb(240, 179, 90), 10);
            PlayDinoSound(DinoSound.Score);
        }

        // --- Running footstep dust puffs ---
        if (!_dinoJumped)
        {
            _dinoRunDustTimer -= dt;
            if (_dinoRunDustTimer <= 0)
            {
                _dinoRunDustTimer = _dinoDucking ? 0.09 : 0.14;
                _dinoDust.Add(new DinoDust
                {
                    X = DinoPlayerX + 10 + NextDinoRand(6),
                    Y = DinoGroundY - 1.5 - NextDinoRand(2),
                    Age = 0,
                    Life = 0.24 + NextDinoRand(0.10),
                    Vx = -24 - NextDinoRand(20),
                    Vy = -6 - NextDinoRand(12)
                });
            }
        }

        // Landing dust trails behind the runner.
        AdvanceDinoDust(dt);

        // --- Collision ---
        if (DinoPlayerHit())
            TriggerDinoGameOver();
    }

    void AdvanceDinoDust(double dt)
    {
        for (int i = _dinoDust.Count - 1; i >= 0; i--)
        {
            var d = _dinoDust[i];
            d.Age += dt;
            d.X += d.Vx * dt - _dinoSpeed * 0.35 * dt; // slides back with the ground
            d.Y += d.Vy * dt;
            if (d.Age >= d.Life || d.X < -20) _dinoDust.RemoveAt(i);
        }
    }

    void AdvanceDinoSparks(double dt)
    {
        for (int i = _dinoSparks.Count - 1; i >= 0; i--)
        {
            var s = _dinoSparks[i];
            s.Age += dt;
            s.X += s.Vx * dt;
            s.Y += s.Vy * dt;
            s.Vy += 260 * dt;
            if (s.Age >= s.Life) _dinoSparks.RemoveAt(i);
        }
    }

    void AdvanceDinoPopups(double dt)
    {
        for (int i = _dinoPopups.Count - 1; i >= 0; i--)
        {
            var p = _dinoPopups[i];
            p.Age += dt;
            p.Y -= 26 * dt;
            if (p.Age >= p.Life) _dinoPopups.RemoveAt(i);
        }
    }

    void SpawnDinoBurst(double x, double y, Color color, int count)
    {
        for (int i = 0; i < count; i++)
        {
            double angle = NextDinoRand(Math.PI * 2);
            double speed = 55 + NextDinoRand(95);
            _dinoSparks.Add(new DinoSpark
            {
                X = x,
                Y = y,
                Vx = Math.Cos(angle) * speed,
                Vy = Math.Sin(angle) * speed - 40,
                Life = 0.35 + NextDinoRand(0.30),
                Size = 1.6 + NextDinoRand(2.0),
                Color = color
            });
        }
    }

    void SpawnDinoDust()
    {
        for (int i = 0; i < 4; i++)
        {
            _dinoDust.Add(new DinoDust
            {
                X = DinoPlayerX + 6 + NextDinoRand(24),
                Y = DinoGroundY - 2 - NextDinoRand(3),
                Age = 0,
                Life = 0.22 + NextDinoRand(0.12),
                Vx = -18 - NextDinoRand(26),
                Vy = -14 - NextDinoRand(22)
            });
        }
    }

    void SpawnDinoObstacle()
    {
        double spawnX = _dinoWidth + 40;
        double t = Math.Clamp((_dinoSpeed - DinoStartSpeed) / (DinoMaxSpeed - DinoStartSpeed), 0, 1);

        // Mid-air hazards appear once the player has warmed up. Three lanes, all relative to
        // the ground line (a standing runner is 54 px tall, a ducking runner is 30 px tall):
        //   variant 0 (high lane): bottom 84..90 px above ground -> must JUMP through it
        //   variant 1 (mid lane) : bottom 40..46 px above ground -> must DUCK under it
        //   variant 2 (low lane) : bottom 14..20 px above ground -> head clips it while standing:
        //                                                           duck (or a well-timed jump)
        bool allowBird = _dinoScore > 80 && NextDinoRand(1) < (0.24 + 0.16 * t);
        if (allowBird)
        {
            int variant = (int)NextDinoRand(3);
            double h = variant switch { 0 => 26, 1 => 22, _ => 24 };
            double offset = variant switch
            {
                0 => -(84 + NextDinoRand(6)),
                1 => -(40 + NextDinoRand(6)),
                _ => -(14 + NextDinoRand(6))
            };
            var bird = new DinoObstacle
            {
                IsBird = true,
                Width = 36,
                Height = h,
                ArtWidth = 46,
                X = spawnX,
                BaseOffset = offset,
                GroundYOffset = offset,
                Variant = variant,
                FlapSpeed = 11 + NextDinoRand(4),
                BobPhase = NextDinoRand(6.28)
            };
            _dinoObstacles.Add(bird);
            return;
        }

        // Cactus: 1-3 in a cluster, taller at higher speed.
        int count = 1;
        double roll = NextDinoRand(1);
        if (_dinoScore > 50 && roll < 0.42) count = 2;
        else if (_dinoScore > 160 && roll < 0.30) count = 3;

        double unitW = 17 + NextDinoRand(5);
        double height = 34 + NextDinoRand(16) + Math.Min(14, _dinoScore / 220.0 * 14);
        double startX = spawnX;
        for (int i = 0; i < count; i++)
        {
            double w = unitW * (0.85 + NextDinoRand(0.3));
            double h = height * (0.85 + NextDinoRand(0.25));
            _dinoObstacles.Add(new DinoObstacle
            {
                X = startX + i * (unitW * 0.78),
                Width = w,
                Height = h,
                ArtWidth = w * 1.35,
                Variant = (int)NextDinoRand(3),
                IsBird = false
            });
        }
    }

    bool DinoPlayerHit()
    {
        // Player hitbox: inset from the drawn silhouette (head to feet), narrowed when ducking,
        // and raised by the jump lift so clearance is tested against the real airborne position.
        // Standing box top = DinoGroundY - DinoPlayerHeight (= _dinoPlayerY on the ground).
        double standingTop = DinoGroundY - DinoPlayerHeight;
        double lift = Math.Max(0, standingTop - _dinoPlayerY);
        double bh = DinoPlayerHeight + (DinoDuckHeight - DinoPlayerHeight) * _dinoDuckBlend;
        // Horizontal inset ~28% of the 44 px visual box (10 px each side -> 24 px wide hitbox).
        double bx = DinoPlayerX + 10;
        double bw = DinoPlayerWidth - 20;
        // Top of the hitbox follows the jump (feet at DinoGroundY - lift when standing).
        double by = DinoGroundY - lift - bh;
        double bheight = bh - 6; // vertical forgiveness: 3 px off the head and 3 px off the feet

        foreach (var o in _dinoObstacles)
        {
            // Obstacle hitbox inset ~25–30% from the visual bounds.
            double oy = o.IsBird ? DinoGroundY + o.GroundYOffset - o.Height : DinoGroundY - o.Height;
            double oh = o.Height;
            double insetTop = o.IsBird ? 3 : Math.Max(4, oh * 0.26);
            double insetBottom = o.IsBird ? 3 : Math.Max(3, oh * 0.10);
            double insetX = Math.Max(3, o.Width * 0.26);
            double ox0 = o.X + insetX;
            double ox1 = o.X + o.Width - insetX;
            double oy0 = oy + insetTop;
            double oy1 = oy + oh - insetBottom;
            if (bx + bw < ox0) continue;
            if (bx > ox1) continue;
            // Vertical clearance: the runner clears the obstacle only when its hitbox bottom
            // (by + bheight) is above the obstacle top (oy0), or its top (by) below oy1.
            if (by + bheight < oy0) continue;
            if (by > oy1) continue;
            return true;
        }
        return false;
    }

    void TriggerDinoGameOver()
    {
        if (_dinoGameOver) return;
        _dinoGameOver = true;
        _dinoCrashAge = 0;
        _dinoShake = 1;
        _dinoDucking = false;
        _dinoVelocityY = 0;
        _dinoFlashUntilUtc = DateTime.UtcNow.AddMilliseconds(140);
        _dinoImpactFlashUntilUtc = DateTime.UtcNow.AddMilliseconds(170);
        SpawnDinoBurst(DinoPlayerX + DinoPlayerWidth * 0.65, _dinoPlayerY + DinoPlayerHeight * 0.5, Color.FromRgb(244, 93, 58), 14);
        PlayDinoSound(DinoSound.Die);
        if (_dinoNewHi)
        {
            PersistDinoSave();
            _dinoMessageUntilUtc = DateTime.UtcNow.AddSeconds(4);
        }
        UpdateDinoHud();
    }

    // =====================================================
    // HUD
    // =====================================================
    static string FormatDinoScore(int score) => score.ToString("D5", CultureInfo.InvariantCulture);



    void UpdateDinoHud()
    {
        if (_dinoScoreText != null)
        {
            if (_dinoScore != _dinoLastHudScore)
            {
                _dinoLastHudScore = _dinoScore;
                _dinoScoreText.Text = FormatDinoScore(_dinoScore);
            }
            bool flash = DateTime.UtcNow < _dinoScoreFlashUntilUtc;
            _dinoScoreText.Foreground = flash ? Br("#F0B35A") : Br("#FFFFFF");
        }
        if (_dinoHiScoreText != null && _dinoHiScore != _dinoLastHudHi)
        {
            _dinoLastHudHi = _dinoHiScore;
            _dinoHiScoreText.Text = "HI " + FormatDinoScore(_dinoHiScore);
        }
        if (_dinoBestBadge != null)
        {
            _dinoBestBadge.Text = _dinoNewHi ? "★ NEW HI SCORE!" : "";
            _dinoBestBadge.Visibility = _dinoNewHi ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_dinoPausedText != null)
        {
            bool paused = _dinoPaused && !_dinoGameOver && _dinoStarted;
            _dinoPausedText.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_dinoReadyText != null)
        {
            bool ready = !_dinoStarted && !_dinoGameOver;
            _dinoReadyText.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_dinoOverlayButton != null)
        {
            // One centred overlay action: Start (READY) → Play Again (GAME OVER) → Resume (PAUSED).
            bool showOverlay = !_dinoStarted || _dinoGameOver || _dinoPaused;
            _dinoOverlayButton.Visibility = showOverlay ? Visibility.Visible : Visibility.Collapsed;
            _dinoOverlayButton.Content = _dinoGameOver ? "Play Again" : (!_dinoStarted ? "Start" : "Resume");
        }
        if (_dinoHintText != null)
        {
            string hint = _dinoGameOver
                ? "Space / Enter / R to run again"
                : _dinoPaused ? "P or Space to resume"
                : _dinoStarted ? (DinoGameSurface?.IsKeyboardFocusWithin == true ? "" : "Click game to focus · Space / ↑ jump · ↓ duck")
                : "Press Space or click Start";
            if (_dinoHintText.Text != hint) _dinoHintText.Text = hint;
            _dinoHintText.Visibility = hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_dinoGameOverText != null)
        {
            bool show = _dinoGameOver;
            _dinoGameOverText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            // The ★ NEW HI badge already announces a record, so the title stays a single line
            // and never collides with the Play Again button underneath.
            if (show && _dinoGameOverText.Text != "GAME OVER") _dinoGameOverText.Text = "GAME OVER";
        }
        if (DinoPauseButton != null)
        {
            string label = _dinoPaused ? "Resume" : "Pause";
            if (!Equals(DinoPauseButton.Content, label)) DinoPauseButton.Content = label;
            // Pause only applies during a run: disabled in READY/IDLE and on GAME OVER.
            DinoPauseButton.IsEnabled = _dinoStarted && !_dinoGameOver;
        }
        if (DinoStartButton != null)
        {
            // The Start pill is only offered when the board is at the READY gate; during a run
            // the Pause/Resume pill takes its place.
            DinoStartButton.Visibility = !_dinoStarted && !_dinoGameOver ? Visibility.Visible : Visibility.Collapsed;
        }
        if (DinoMuteButton != null)
        {
            string label = _dinoMuted ? "🔇 Muted" : "🔊 Sound";
            if (!Equals(DinoMuteButton.Content, label)) DinoMuteButton.Content = label;
            string tip = _dinoMuted ? "Unmute game sounds" : "Mute game sounds";
            if (!Equals(DinoMuteButton.ToolTip, tip)) DinoMuteButton.ToolTip = tip;
            DinoMuteButton.Foreground = _dinoMuted ? Br("#8C8E9A") : Br("#E6E7EE");
        }
    }

    // =====================================================
    // Rendering — everything is vector WPF art, drawn into one DrawingGroup per frame.
    // =====================================================
    void BuildDinoVisual()
    {
        if (_dinoCanvas != null) return;
        if (DinoGameSurface == null) return;

        // The playfield fills the full width of the Dino Runner card (no inner box): the
        // logical height stays 190, so the scene is drawn 1:1 at the surface's real width and
        // the sky/ground/clouds/obstacles span edge to edge. A uniform Viewbox would letterbox
        // it into a narrow box, so instead the canvas is stretched horizontally to the card.
        var canvas = new Canvas
        {
            Width = _dinoWidth,
            Height = DinoGameHeight,
            ClipToBounds = false,
            Background = Brushes.Transparent,
            Focusable = false
        };
        _dinoCanvas = canvas;

        // Sky / parallax layers / ground / obstacles / runner are baked each frame into
        // _dinoSpriteGroup and shown through one Image. Overlay text is real TextBlocks
        // positioned on the canvas so score/HI are crisp and accessible.
        var image = new Image
        {
            Width = _dinoWidth,
            Height = DinoGameHeight,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        _dinoImage = image;
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(image, EdgeMode.Unspecified);
        canvas.Children.Add(image);

        _dinoBestBadge = MakeOverlayText("", 11, "#F0B35A", FontWeights.Bold);
        Canvas.SetLeft(_dinoBestBadge, 18);
        Canvas.SetTop(_dinoBestBadge, 14);
        canvas.Children.Add(_dinoBestBadge);

        _dinoScoreText = MakeOverlayText("00000", 17, "#FFFFFF", FontWeights.Bold);
        Canvas.SetRight(_dinoScoreText, 124);
        Canvas.SetTop(_dinoScoreText, 10);
        canvas.Children.Add(_dinoScoreText);

        _dinoHiScoreText = MakeOverlayText("HI 00000", 12.5, "#A1A1AA", FontWeights.SemiBold);
        Canvas.SetRight(_dinoHiScoreText, 18);
        Canvas.SetTop(_dinoHiScoreText, 14);
        canvas.Children.Add(_dinoHiScoreText);

        _dinoGameOverText = MakeOverlayText("GAME OVER", 20, "#FFFFFF", FontWeights.Bold);
        _dinoGameOverText.TextAlignment = TextAlignment.Center;
        _dinoGameOverText.Width = _dinoWidth;
        Canvas.SetTop(_dinoGameOverText, 44);
        canvas.Children.Add(_dinoGameOverText);

        _dinoPausedText = MakeOverlayText("PAUSED", 19, "#FFFFFF", FontWeights.Bold);
        _dinoPausedText.TextAlignment = TextAlignment.Center;
        _dinoPausedText.Width = _dinoWidth;
        _dinoPausedText.Margin = new Thickness(16, 0, 0, 0);
        Canvas.SetTop(_dinoPausedText, 44);
        _dinoPausedText.Visibility = Visibility.Collapsed;
        canvas.Children.Add(_dinoPausedText);

        _dinoReadyText = MakeOverlayText("READY", 19, "#FFFFFF", FontWeights.Bold);
        _dinoReadyText.TextAlignment = TextAlignment.Center;
        _dinoReadyText.Width = _dinoWidth;
        Canvas.SetTop(_dinoReadyText, 44);
        _dinoReadyText.Visibility = Visibility.Collapsed;
        canvas.Children.Add(_dinoReadyText);

        // One overlay action button shared by READY (Start) / PAUSED (Resume) / GAME OVER (Play Again).
        _dinoOverlayButton = new Button
        {
            Content = "Start",
            Style = TryFindResource("PillPrimary") as Style ?? TryFindResource("Pill") as Style,
            Padding = new Thickness(18, 6, 18, 6),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 104,
            Focusable = false,
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed
        };
        _dinoOverlayButton.Click += DinoOverlayAction_Click;
        Canvas.SetLeft(_dinoOverlayButton, (_dinoWidth - 104) / 2);
        Canvas.SetTop(_dinoOverlayButton, 86);
        canvas.Children.Add(_dinoOverlayButton);

        _dinoHintText = MakeOverlayText("", 11, "#9CA0AD", FontWeights.SemiBold);
        _dinoHintText.TextAlignment = TextAlignment.Center;
        _dinoHintText.Width = _dinoWidth;
        Canvas.SetTop(_dinoHintText, DinoGameHeight - 19);
        canvas.Children.Add(_dinoHintText);

        // Host the canvas directly (no letterboxing Viewbox): the canvas is the playfield and is
        // sized to the card width on every layout pass, so ground/clouds/obstacles span the full
        // Dino Runner card edge to edge with no inner box or hard cut.
        DinoGameSurface.Child = canvas;
        DinoGameSurface.SizeChanged += DinoSurface_SizeChanged;
        DinoGameSurface.Loaded += (_, _) => ApplyDinoSurfaceWidth();
        ApplyDinoSurfaceWidth();
        UpdateDinoHud();
    }

    void DinoSurface_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyDinoSurfaceWidth();

    /// <summary>Maps the real card width onto the playfield so the track fills it edge to edge.</summary>
    void ApplyDinoSurfaceWidth()
    {
        if (DinoGameSurface == null) return;
        double w = DinoGameSurface.ActualWidth;
        if (double.IsNaN(w) || w <= 0) w = DinoGameSurface.Width;
        if (double.IsNaN(w) || w <= 0) return;
        // Subtract the surface border (1 px each side) so the canvas sits flush inside it.
        w = Math.Max(320, w - DinoGameSurface.BorderThickness.Left - DinoGameSurface.BorderThickness.Right);
        if (Math.Abs(w - _dinoWidth) < 0.5) return;
        _dinoWidth = w;
        if (_dinoCanvas != null) _dinoCanvas.Width = w;
        if (_dinoImage != null) _dinoImage.Width = w;
        foreach (var child in _dinoCanvas?.Children.OfType<TextBlock>() ?? Enumerable.Empty<TextBlock>())
        {
            if (child == _dinoBestBadge) continue;
            if (child == _dinoScoreText || child == _dinoHiScoreText) continue; // right-anchored
            child.Width = w;
        }
        if (_dinoGameOverText != null) _dinoGameOverText.Width = w;
        if (_dinoPausedText != null) _dinoPausedText.Width = w;
        if (_dinoReadyText != null) _dinoReadyText.Width = w;
        if (_dinoHintText != null) _dinoHintText.Width = w;
        if (_dinoOverlayButton != null) Canvas.SetLeft(_dinoOverlayButton, (w - _dinoOverlayButton.MinWidth) / 2);
        RenderDinoFrame();
    }

    static TextBlock MakeOverlayText(string text, double size, string brush, FontWeight weight) =>
        new()
        {
            Text = text,
            FontSize = size,
            Foreground = Br(brush),
            FontWeight = weight,
            FontFamily = new FontFamily("Segoe UI")
        };

    void RenderDinoFrame()
    {
        BuildDinoVisual();
        if (_dinoCanvas == null || _dinoImage == null) return;

        var bounds = new Rect(0, 0, _dinoWidth, DinoGameHeight);
        var clip = new RectangleGeometry(bounds);
        clip.Freeze();

        var group = new DrawingGroup { ClipGeometry = clip };
        group.SetValue(RenderOptions.EdgeModeProperty, EdgeMode.Unspecified);
        using (DrawingContext dc = group.Open())
        {
            dc.PushClip(clip);
            DrawDinoBackground(dc);
            DrawDinoFarClouds(dc);
            DrawDinoHills(dc);
            DrawDinoClouds(dc);
            DrawDinoGround(dc);
            DrawDinoDust(dc);
            DrawDinoObstacles(dc);
            DrawDinoPlayer(dc);
            DrawDinoSparksAndPopups(dc);
            DrawDinoOverlayShade(dc);
            dc.Pop();
        }
        group.Freeze();

        _dinoSpriteGroup = group;
        var imageSource = new DrawingImage(group);
        imageSource.Freeze();
        _dinoImage.Source = imageSource;
    }

    static LinearGradientBrush DinoLinearGradient(Color a, Color b, double angle = 90) =>
        new(a, b, angle);

    static Color LerpColor(Color a, Color b, double t) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * t),
        (byte)(a.G + (b.G - a.G) * t),
        (byte)(a.B + (b.B - a.B) * t));

    double BiomeSmoothT()
    {
        double t = Math.Clamp(_dinoBiomeBlend, 0, 1);
        return t * t * (3.0 - 2.0 * t); // smoothstep for gentle transitions
    }

    DinoBiomePalette GetBlendedBiomePalette()
    {
        var a = DinoBiomes[(int)_dinoFromBiome];
        var b = DinoBiomes[(int)_dinoToBiome];
        double t = BiomeSmoothT();
        return new DinoBiomePalette(
            b.Name,
            LerpColor(a.SkyTop, b.SkyTop, t),
            LerpColor(a.SkyBot, b.SkyBot, t),
            LerpColor(a.GlowColor, b.GlowColor, t),
            (byte)(a.GlowAlpha + (b.GlowAlpha - a.GlowAlpha) * t),
            a.GlowY + (b.GlowY - a.GlowY) * t,
            LerpColor(a.FarHill, b.FarHill, t),
            LerpColor(a.NearHill, b.NearHill, t),
            LerpColor(a.HillEdge, b.HillEdge, t),
            LerpColor(a.CloudTop, b.CloudTop, t),
            LerpColor(a.CloudBot, b.CloudBot, t),
            LerpColor(a.GroundTop, b.GroundTop, t),
            LerpColor(a.GroundBot, b.GroundBot, t),
            LerpColor(a.RoadLine, b.RoadLine, t),
            LerpColor(a.RoadHi, b.RoadHi, t),
            LerpColor(a.Pebble, b.Pebble, t),
            a.StarAlpha + (b.StarAlpha - a.StarAlpha) * t,
            a.SunAlpha + (b.SunAlpha - a.SunAlpha) * t,
            t >= 0.5 ? b.IsLight : a.IsLight);
    }

    void DrawDinoBackground(DrawingContext dc)
    {
        var p = GetBlendedBiomePalette();
        var rect = new Rect(0, 0, _dinoWidth, DinoGameHeight);
        var sky = DinoLinearGradient(p.SkyTop, p.SkyBot, 90);
        sky.Freeze();
        dc.DrawRectangle(sky, null, rect);

        // Soft unclipped ambient sun / sky glow.
        var glow = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(p.GlowAlpha, p.GlowColor.R, p.GlowColor.G, p.GlowColor.B), 0.0));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(p.GlowAlpha * 0.4), p.GlowColor.R, p.GlowColor.G, p.GlowColor.B), 0.45));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, p.GlowColor.R, p.GlowColor.G, p.GlowColor.B), 1.0));
        glow.Freeze();
        double accentX = _dinoWidth * 0.78;
        dc.DrawEllipse(glow, null, new Point(accentX, p.GlowY), 140, 140);

        // Soft circular sun disc for Morning / Evening / Village / Desert.
        if (p.SunAlpha > 0.04)
        {
            var sun = new SolidColorBrush(Color.FromArgb((byte)(200 * p.SunAlpha), p.GlowColor.R, p.GlowColor.G, p.GlowColor.B));
            sun.Freeze();
            dc.DrawEllipse(sun, null, new Point(accentX, p.GlowY), 14, 14);
        }

        // Subtle twinkling stars (Night / Evening / City).
        if (p.StarAlpha > 0.04)
        {
            for (int i = 0; i < 14; i++)
            {
                double sx = ((i * 97.3 + 29.0) % Math.Max(1, _dinoWidth - 20)) + 10;
                double sy = 14 + (i * 43.7) % 68;
                double twinkle = 0.45 + 0.55 * Math.Sin(_dinoTime * (1.1 + (i % 4) * 0.35) + i * 1.7);
                byte a = (byte)((40 + 70 * twinkle) * p.StarAlpha);
                var starBrush = new SolidColorBrush(Color.FromArgb(a, 218, 224, 240));
                starBrush.Freeze();
                double r = (i % 5 == 0) ? 1.3 : 0.85;
                dc.DrawEllipse(starBrush, null, new Point(sx, sy), r, r);
            }

            // Occasional shooting star gliding diagonally across the upper sky.
            if (_dinoStarLife > 0)
            {
                double sp = Math.Clamp(_dinoStarAge / _dinoStarLife, 0, 1);
                double fade = Math.Sin(sp * Math.PI) * p.StarAlpha;
                double headX = _dinoStarX - sp * 120;
                double headY = _dinoStarY + sp * 38;
                var trail = new LinearGradientBrush(
                    Color.FromArgb((byte)(170 * fade), 235, 240, 255),
                    Color.FromArgb(0, 235, 240, 255),
                    new Point(0, 0), new Point(1, 0));
                trail.Freeze();
                dc.DrawLine(new Pen(trail, 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    new Point(headX, headY), new Point(headX + 34, headY - 11));
                var headBrush = new SolidColorBrush(Color.FromArgb((byte)(210 * fade), 255, 255, 255));
                headBrush.Freeze();
                dc.DrawEllipse(headBrush, null, new Point(headX, headY), 1.4, 1.4);
            }
        }

        // Horizon haze across the full card width.
        var haze = new LinearGradientBrush(
            Color.FromArgb(0, p.SkyBot.R, p.SkyBot.G, p.SkyBot.B),
            Color.FromArgb(115, p.FarHill.R, p.FarHill.G, p.FarHill.B), 90);
        haze.Freeze();
        dc.DrawRectangle(haze, null, new Rect(0, DinoGroundY - 62, _dinoWidth, 62));

        // Subtle scene badge in top-left corner so user can see current environment (fades cleanly).
        if (!_dinoNewHi)
        {
            var badgeTypeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var badgeText = new FormattedText(p.Name, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                badgeTypeface, 9.5, new SolidColorBrush(Color.FromArgb(190, 235, 238, 245)), dpi);
            var chipBg = new SolidColorBrush(Color.FromArgb(95, 13, 14, 17));
            chipBg.Freeze();
            dc.DrawRoundedRectangle(chipBg, null, new Rect(14, 11, badgeText.Width + 12, 17), 8, 8);
            dc.DrawText(badgeText, new Point(20, 12.8));
        }
    }

    void DrawDinoFarClouds(DrawingContext dc)
    {
        var p = GetBlendedBiomePalette();
        var far = new SolidColorBrush(Color.FromArgb(120, p.CloudBot.R, p.CloudBot.G, p.CloudBot.B));
        far.Freeze();
        var farLight = new SolidColorBrush(Color.FromArgb(135, p.CloudTop.R, p.CloudTop.G, p.CloudTop.B));
        farLight.Freeze();
        foreach (var c in _dinoFarClouds)
        {
            double s = c.Scale;
            double x = c.X, y = c.Y;
            dc.DrawEllipse(far, null, new Point(x, y), 20 * s, 7 * s);
            dc.DrawEllipse(far, null, new Point(x + 15 * s, y - 4 * s), 14 * s, 8 * s);
            dc.DrawEllipse(far, null, new Point(x + 30 * s, y + 1 * s), 17 * s, 7 * s);
            dc.DrawEllipse(farLight, null, new Point(x + 15 * s, y - 6 * s), 8 * s, 4 * s);
        }
    }

    void DrawDinoHills(DrawingContext dc)
    {
        var p = GetBlendedBiomePalette();
        double t = BiomeSmoothT();

        // Cross-fade biome silhouettes smoothly so switching worlds never snaps abruptly.
        if (t < 0.999)
        {
            dc.PushOpacity(1.0 - t);
            DrawBiomeLayer(dc, _dinoFromBiome, p);
            dc.Pop();
        }
        if (t > 0.001)
        {
            dc.PushOpacity(t);
            DrawBiomeLayer(dc, _dinoToBiome, p);
            dc.Pop();
        }

        // Subtle wind/speed lines when running fast so ramping speed feels energetic.
        if (_dinoStarted && !_dinoGameOver && !_dinoPaused && _dinoScore > 100)
        {
            double intensity = Math.Clamp((_dinoScore - 100) / 300.0, 0, 1);
            var lineBrush = new SolidColorBrush(Color.FromArgb((byte)(22 + 34 * intensity), 220, 226, 240));
            lineBrush.Freeze();
            var linePen = new Pen(lineBrush, 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            for (int i = 0; i < 4; i++)
            {
                double span = _dinoWidth + 140;
                double lx = _dinoWidth - (((_dinoDistance * (1.2 + i * 0.25)) + i * 190) % span);
                double ly = 42 + i * 27;
                dc.DrawLine(linePen, new Point(lx, ly), new Point(lx + 24 + i * 8, ly));
            }
        }
    }

    void DrawBiomeLayer(DrawingContext dc, DinoBiome biome, DinoBiomePalette p)
    {
        var farBrush = new SolidColorBrush(p.FarHill);
        farBrush.Freeze();
        var nearBrush = new SolidColorBrush(p.NearHill);
        nearBrush.Freeze();
        var edgePen = new Pen(new SolidColorBrush(p.HillEdge), 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        edgePen.Freeze();

        if (biome == DinoBiome.Mountain)
        {
            // Tall jagged peaks with subtle snow caps.
            double scroll = _dinoDistance * 0.14;
            const double span = 120;
            int count = (int)Math.Ceiling(_dinoWidth / span) + 2;
            var snowBrush = new SolidColorBrush(Color.FromArgb(165, 226, 236, 248));
            snowBrush.Freeze();
            for (int i = -1; i <= count; i++)
            {
                double bx = i * span - (scroll % span);
                double peakH = 54 + ((i & 1) == 0 ? 18 : 6);
                double peakX = bx + span * 0.5;
                double peakY = DinoGroundY - peakH;
                var peak = new StreamGeometry();
                using (var ctx = peak.Open())
                {
                    ctx.BeginFigure(new Point(bx - 16, DinoGroundY + 2), true, true);
                    ctx.LineTo(new Point(peakX, peakY), true, true);
                    ctx.LineTo(new Point(bx + span + 16, DinoGroundY + 2), true, true);
                }
                peak.Freeze();
                dc.DrawGeometry((i & 1) == 0 ? farBrush : nearBrush, edgePen, peak);

                var snow = new StreamGeometry();
                using (var ctx = snow.Open())
                {
                    ctx.BeginFigure(new Point(peakX, peakY), true, true);
                    ctx.LineTo(new Point(peakX - 18, peakY + 20), true, true);
                    ctx.LineTo(new Point(peakX - 6, peakY + 15), true, true);
                    ctx.LineTo(new Point(peakX + 6, peakY + 20), true, true);
                    ctx.LineTo(new Point(peakX + 18, peakY + 18), true, true);
                }
                snow.Freeze();
                dc.DrawGeometry(snowBrush, null, snow);
            }
            return;
        }

        if (biome == DinoBiome.City)
        {
            // Layered city skyline with tiny lit glowing windows.
            var winWarm = new SolidColorBrush(Color.FromArgb(190, 245, 206, 118));
            winWarm.Freeze();
            var winCool = new SolidColorBrush(Color.FromArgb(150, 148, 198, 240));
            winCool.Freeze();

            double farScroll = _dinoDistance * 0.12;
            const double farUnit = 46;
            int farCount = (int)Math.Ceiling(_dinoWidth / farUnit) + 2;
            for (int i = -1; i <= farCount; i++)
            {
                double x = i * farUnit - (farScroll % farUnit);
                double h = 34 + ((Math.Abs(i * 37 + 13)) % 44);
                dc.DrawRectangle(farBrush, null, new Rect(x, DinoGroundY - h, farUnit - 6, h + 2));
            }

            double nearScroll = _dinoDistance * 0.24;
            const double nearUnit = 58;
            int nearCount = (int)Math.Ceiling(_dinoWidth / nearUnit) + 2;
            for (int i = -1; i <= nearCount; i++)
            {
                double x = i * nearUnit - (nearScroll % nearUnit);
                int seed = Math.Abs(i * 53 + 7);
                double h = 28 + (seed % 46);
                double w = 36 + (seed % 14);
                dc.DrawRectangle(nearBrush, edgePen, new Rect(x, DinoGroundY - h, w, h + 2));
                // Glowing lit windows grid.
                for (double wy = DinoGroundY - h + 6; wy < DinoGroundY - 8; wy += 9)
                {
                    for (double wx = x + 5; wx < x + w - 8; wx += 8)
                    {
                        if (((int)(wx + wy + seed) % 3) != 0) continue;
                        dc.DrawRectangle(((int)wx % 2 == 0) ? winWarm : winCool, null, new Rect(wx, wy, 3.5, 4.5));
                    }
                }
            }
            return;
        }

        // Default smooth rolling hills (Night / Morning / Evening / Village / Desert).
        double farS = _dinoDistance * 0.10;
        var farGeo = new StreamGeometry();
        using (var ctx = farGeo.Open())
        {
            ctx.BeginFigure(new Point(-10, DinoGroundY + 2), true, true);
            const double step = 22;
            for (double x = -10; x <= _dinoWidth + step + 10; x += step)
            {
                double wx = (x + farS) * (biome == DinoBiome.Desert ? 0.009 : 0.011);
                double amp = biome == DinoBiome.Desert ? 12 : 14;
                double y = DinoGroundY - 38 - Math.Sin(wx + 0.8) * amp - Math.Sin(wx * 0.55) * 8;
                ctx.LineTo(new Point(x, y), true, true);
            }
            ctx.LineTo(new Point(_dinoWidth + step + 10, DinoGroundY + 2), true, true);
        }
        farGeo.Freeze();
        dc.DrawGeometry(farBrush, null, farGeo);

        double nearS = _dinoDistance * 0.22;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(-10, DinoGroundY + 2), true, true);
            const double step = 18;
            for (double x = -10; x <= _dinoWidth + step + 10; x += step)
            {
                double wx = (x + nearS) * (biome == DinoBiome.Desert ? 0.014 : 0.017);
                double y = DinoGroundY - 22 - Math.Sin(wx) * 9 - Math.Sin(wx * 0.43 + 1.2) * 6;
                ctx.LineTo(new Point(x, y), true, true);
            }
            ctx.LineTo(new Point(_dinoWidth + step + 10, DinoGroundY + 2), true, true);
        }
        geo.Freeze();
        dc.DrawGeometry(nearBrush, edgePen, geo);

        if (biome == DinoBiome.Village)
        {
            // Cozy village houses & round trees drifting slowly along the ridge.
            double vScroll = _dinoDistance * 0.28;
            const double vUnit = 155;
            int vCount = (int)Math.Ceiling(_dinoWidth / vUnit) + 2;
            var roofBrush = new SolidColorBrush(Color.FromRgb(118, 62, 52));
            roofBrush.Freeze();
            var wallBrush = new SolidColorBrush(Color.FromRgb(168, 152, 130));
            wallBrush.Freeze();
            var winGlow = new SolidColorBrush(Color.FromRgb(255, 224, 138));
            winGlow.Freeze();
            var trunkBrush = new SolidColorBrush(Color.FromRgb(74, 52, 36));
            trunkBrush.Freeze();
            var leafBrush = new SolidColorBrush(Color.FromRgb(64, 108, 66));
            leafBrush.Freeze();

            for (int i = -1; i <= vCount; i++)
            {
                double hx = i * vUnit - (vScroll % vUnit) + 30;
                // Little cottage
                dc.DrawRectangle(wallBrush, null, new Rect(hx, DinoGroundY - 18, 22, 18));
                var roof = new StreamGeometry();
                using (var ctx = roof.Open())
                {
                    ctx.BeginFigure(new Point(hx - 4, DinoGroundY - 18), true, true);
                    ctx.LineTo(new Point(hx + 11, DinoGroundY - 30), true, true);
                    ctx.LineTo(new Point(hx + 26, DinoGroundY - 18), true, true);
                }
                roof.Freeze();
                dc.DrawGeometry(roofBrush, null, roof);
                dc.DrawRectangle(winGlow, null, new Rect(hx + 6, DinoGroundY - 12, 4, 4));
                dc.DrawRectangle(winGlow, null, new Rect(hx + 13, DinoGroundY - 12, 4, 4));

                // Round tree beside cottage
                double tx = hx + 58;
                dc.DrawRectangle(trunkBrush, null, new Rect(tx - 2, DinoGroundY - 16, 4, 16));
                dc.DrawEllipse(leafBrush, null, new Point(tx, DinoGroundY - 22), 11, 10);
            }
        }
    }

    void DrawDinoClouds(DrawingContext dc)
    {
        var p = GetBlendedBiomePalette();
        var cloud = DinoLinearGradient(p.CloudTop, p.CloudBot, 90);
        cloud.Freeze();
        var cloudLight = new SolidColorBrush(p.CloudTop);
        cloudLight.Freeze();
        foreach (var c in _dinoClouds)
        {
            double s = c.Scale;
            double x = c.X, y = c.Y;
            dc.DrawEllipse(cloud, null, new Point(x, y), 18 * s, 8 * s);
            dc.DrawEllipse(cloud, null, new Point(x + 16 * s, y - 4 * s), 15 * s, 9.5 * s);
            dc.DrawEllipse(cloud, null, new Point(x + 32 * s, y + 1 * s), 16 * s, 8 * s);
            dc.DrawEllipse(cloudLight, null, new Point(x + 15 * s, y - 8 * s), 9 * s, 4 * s);
            dc.DrawRectangle(cloud, null, new Rect(x - 14 * s, y, 46 * s, 7 * s));
        }
    }

    void DrawDinoGround(DrawingContext dc)
    {
        var p = GetBlendedBiomePalette();
        var under = DinoLinearGradient(p.GroundTop, p.GroundBot, 90);
        under.Freeze();
        dc.DrawRectangle(under, null, new Rect(0, DinoGroundY + 1, _dinoWidth, DinoGameHeight - DinoGroundY - 1));

        var lineBrush = new SolidColorBrush(p.RoadLine);
        lineBrush.Freeze();
        var pebble = new SolidColorBrush(p.Pebble);
        pebble.Freeze();
        var underPebble = new SolidColorBrush(Color.FromArgb(140, p.Pebble.R, p.Pebble.G, p.Pebble.B));
        underPebble.Freeze();

        // Slow under-layer (0.55x scroll).
        double slow = _dinoDistance * 0.55;
        double slowOffset = slow % 96;
        for (double x = -96; x < _dinoWidth + 96; x += 48)
        {
            double px = x - slowOffset;
            dc.DrawRectangle(underPebble, null, new Rect(px, DinoGroundY + 10, 14, 1.6));
            dc.DrawRectangle(underPebble, null, new Rect(px + 20, DinoGroundY + 15, 8, 1.4));
            dc.DrawRectangle(underPebble, null, new Rect(px + 34, DinoGroundY + 7, 6, 1.4));
        }

        // Surface line with a subtle highlight so it reads as a lit edge.
        var main = new Pen(lineBrush, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        main.Freeze();
        dc.DrawLine(main, new Point(0, DinoGroundY + 0.8), new Point(_dinoWidth, DinoGroundY + 0.8));
        var surfaceHi = new Pen(new SolidColorBrush(p.RoadHi), 0.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        surfaceHi.Freeze();
        dc.DrawLine(surfaceHi, new Point(0, DinoGroundY - 0.2), new Point(_dinoWidth, DinoGroundY - 0.2));

        // Fast top-layer dashes (city uses clean road lane stripes, others use pebbles).
        double offset = _dinoDistance % 64;
        for (double x = -64; x < _dinoWidth + 64; x += 32)
        {
            double px = x - offset;
            if (_dinoToBiome == DinoBiome.City && _dinoBiomeBlend > 0.5)
            {
                dc.DrawRectangle(pebble, null, new Rect(px, DinoGroundY + 5.0, 15, 2.0));
            }
            else
            {
                dc.DrawRectangle(pebble, null, new Rect(px, DinoGroundY + 3.2, 6, 1.8));
                dc.DrawRectangle(pebble, null, new Rect(px + 12, DinoGroundY + 5.6, 3.2, 1.5));
            }
        }

        // Subtle small grass tufts scrolling along the horizon edge (skipped in City/Desert).
        if (_dinoToBiome != DinoBiome.City && _dinoToBiome != DinoBiome.Desert)
        {
            var tuftPen = new Pen(new SolidColorBrush(p.HillEdge), 1.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            tuftPen.Freeze();
            double tuftOffset = (_dinoDistance * 0.85) % 140;
            for (double x = -140; x < _dinoWidth + 140; x += 140)
            {
                double tx = x - tuftOffset + 42;
                dc.DrawLine(tuftPen, new Point(tx, DinoGroundY), new Point(tx - 2.5, DinoGroundY - 4.5));
                dc.DrawLine(tuftPen, new Point(tx, DinoGroundY), new Point(tx + 0.5, DinoGroundY - 5.5));
                dc.DrawLine(tuftPen, new Point(tx, DinoGroundY), new Point(tx + 3.0, DinoGroundY - 4.0));
            }
        }
    }

    void DrawDinoDust(DrawingContext dc)
    {
        foreach (var d in _dinoDust)
        {
            double k = Math.Clamp(1 - d.Age / d.Life, 0, 1);
            byte alpha = (byte)(k * 120);
            var b = new SolidColorBrush(Color.FromArgb(alpha, 190, 196, 212));
            b.Freeze();
            dc.DrawEllipse(b, null, new Point(d.X, d.Y), 1.5 + k * 2.2, 1.2 + k * 1.4);
        }
    }

    void DrawDinoObstacles(DrawingContext dc)
    {
        foreach (var o in _dinoObstacles)
        {
            if (o.IsBird) DrawDinoBird(dc, o);
            else DrawDinoCactus(dc, o);
        }
    }

    void DrawDinoBird(DrawingContext dc, DinoObstacle o)
    {
        // Pterodactyl-style hazard, drawn with a layered gradient body and flapping wings.
        double x = o.X + (o.Width - o.ArtWidth) * 0.5;
        double y = DinoGroundY + o.GroundYOffset - o.Height;
        double bob = y + (o.Height - 24) * 0.5;
        var body = new LinearGradientBrush(Color.FromRgb(196, 202, 216), Color.FromRgb(116, 122, 140), 90);
        body.Freeze();
        var wingBrush = new LinearGradientBrush(Color.FromRgb(160, 167, 184), Color.FromRgb(92, 98, 114), 90);
        wingBrush.Freeze();
        var ink = Br("#0D0E11");
        double flap = Math.Sin(o.WingPhase);
        double wingLift = flap * 9;

        // Far wing (behind the body), slightly darker, for depth.
        var farWing = new StreamGeometry();
        using (var ctx = farWing.Open())
        {
            ctx.BeginFigure(new Point(x + 18, bob + 10), true, true);
            ctx.LineTo(new Point(x + 34, bob + 10 + wingLift * 0.55), true, true);
            ctx.LineTo(new Point(x + 44, bob + 15), true, true);
            ctx.LineTo(new Point(x + 26, bob + 15), true, true);
        }
        farWing.Freeze();
        dc.DrawGeometry(Br("#5F6575"), null, farWing);

        // Tail (swept back to the right).
        var tail = new StreamGeometry();
        using (var ctx = tail.Open())
        {
            ctx.BeginFigure(new Point(x + 30, bob + 11), true, true);
            ctx.LineTo(new Point(x + 46, bob + 7), true, true);
            ctx.LineTo(new Point(x + 42, bob + 14), true, true);
            ctx.LineTo(new Point(x + 30, bob + 15), true, true);
        }
        tail.Freeze();
        dc.DrawGeometry(body, null, tail);

        // Body
        dc.DrawRoundedRectangle(body, null, new Rect(x + 8, bob + 7, 30, 10), 5, 5);
        // Head (left-facing)
        dc.DrawEllipse(body, null, new Point(x + 11, bob + 7), 6.2, 5.2);
        // Crest
        var crest = new StreamGeometry();
        using (var ctx = crest.Open())
        {
            ctx.BeginFigure(new Point(x + 12, bob + 2.5), true, true);
            ctx.LineTo(new Point(x + 22, bob), true, true);
            ctx.LineTo(new Point(x + 16, bob + 5), true, true);
        }
        crest.Freeze();
        dc.DrawGeometry(wingBrush, null, crest);
        // Beak
        var beak = new StreamGeometry();
        using (var ctx = beak.Open())
        {
            ctx.BeginFigure(new Point(x + 6, bob + 6.5), true, true);
            ctx.LineTo(new Point(x - 8, bob + 9.5), true, true);
            ctx.LineTo(new Point(x + 6, bob + 11.5), true, true);
        }
        beak.Freeze();
        dc.DrawGeometry(body, null, beak);

        // Near wing (flapping) — the main readable silhouette.
        var nearWing = new StreamGeometry();
        using (var ctx = nearWing.Open())
        {
            ctx.BeginFigure(new Point(x + 16, bob + 10), true, true);
            ctx.LineTo(new Point(x + 24, bob + 10 - wingLift), true, true);
            ctx.LineTo(new Point(x + 34, bob + 2 - wingLift * 0.8), true, true);
            ctx.LineTo(new Point(x + 33, bob + 12), true, true);
            ctx.LineTo(new Point(x + 22, bob + 14), true, true);
        }
        nearWing.Freeze();
        dc.DrawGeometry(wingBrush, null, nearWing);

        // Rim highlight along the back + eye.
        dc.DrawLine(new Pen(Br("#DDE1EC"), 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(x + 16, bob + 8.4), new Point(x + 32, bob + 8.4));
        dc.DrawEllipse(ink, null, new Point(x + 9, bob + 6), 1.4, 1.4);
    }

    void DrawDinoCactus(DrawingContext dc, DinoObstacle o)
    {
        // Cactus with layered gradient shading (lit left edge, dark right side, rim highlight).
        double w = o.Width, h = o.Height;
        double x = o.X, top = DinoGroundY - h;
        var body = new LinearGradientBrush(Color.FromRgb(122, 143, 160), Color.FromRgb(70, 86, 100), 0);
        body.Freeze();
        var arm = new LinearGradientBrush(Color.FromRgb(106, 126, 143), Color.FromRgb(60, 74, 88), 0);
        arm.Freeze();
        var rim = Br("#A6BDD0");
        var shadow = Br("#3A4A57");

        // Contact shadow
        dc.DrawEllipse(Br("#0A0B0E"), null, new Point(x + w * 0.5, DinoGroundY + 1.2), w * 0.75, 2.2);

        // Left arm (behind trunk)
        dc.DrawRoundedRectangle(arm, null, new Rect(x - w * 0.10, top + h * 0.36, w * 0.36, 5), 2.2, 2.2);
        dc.DrawRoundedRectangle(arm, null, new Rect(x - w * 0.10, top + h * 0.36, 5, h * 0.26), 2.2, 2.2);
        // Right arm
        dc.DrawRoundedRectangle(arm, null, new Rect(x + w * 0.74, top + h * 0.48, w * 0.36, 5), 2.2, 2.2);
        dc.DrawRoundedRectangle(arm, null, new Rect(x + w * 1.04, top + h * 0.48, 5, h * 0.24), 2.2, 2.2);
        // Trunk
        dc.DrawRoundedRectangle(body, null, new Rect(x + w * 0.28, top, w * 0.44, h), 3.2, 3.2);
        // Lit left edge + dark right shade + top rim
        dc.DrawRoundedRectangle(Br("#8FA8BC"), null, new Rect(x + w * 0.30, top + 3, 2.2, h - 5), 1.1, 1.1);
        dc.DrawRoundedRectangle(shadow, null, new Rect(x + w * 0.62, top + 4, 2.6, h - 6), 1.2, 1.2);
        dc.DrawLine(new Pen(rim, 1.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(x + w * 0.34, top + 1.6), new Point(x + w * 0.66, top + 1.6));
        // Spines for a crisp silhouette
        dc.DrawLine(new Pen(shadow, 1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(x + w * 0.28, top + h * 0.22), new Point(x + w * 0.16, top + h * 0.20));
        dc.DrawLine(new Pen(shadow, 1) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(x + w * 0.72, top + h * 0.30), new Point(x + w * 0.84, top + h * 0.28));
    }

    // ---------- Human runner (articulated athlete, 2D crisp + 2.5D shaded) ----------
    struct DinoPose
    {
        public Point Pelvis;
        public Point Chest;
        public Point Head;
        public double TorsoWidth;
        public Point KneeFront, FootFront;
        public Point KneeBack, FootBack;
        public Point ElbowFront, HandFront;
        public Point ElbowBack, HandBack;
        public bool Airborne;      // jump arc: contact shadow stays on the ground
        public bool GoodPose;      // run / idle / jump / duck (KO pose suppresses the shadow)
        public bool Ducking;       // low slide pose: tuck the head, stretched silhouette
        public bool GameOver;      // KO pose
        public double Lift;        // vertical distance from the ground (for shading/shadow)
    }

    static Point DinoAt(Point origin, double angleDeg, double length)
    {
        double a = angleDeg * Math.PI / 180.0;
        // Angles: 0 = pointing straight down, positive = swung toward the back (+X), negative = forward (-X).
        return new Point(origin.X + Math.Sin(a) * length, origin.Y + Math.Cos(a) * length);
    }

    static StreamGeometry DinoBodyGeometry(Point a, Point b, double rA, double rB)
    {
        var g = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = g.Open())
        {
            DinoAddCapsule(ctx, a, b, rA, rB);
            DinoAddDisc(ctx, a, rA);
            DinoAddDisc(ctx, b, rB);
        }
        g.Freeze();
        return g;
    }

    static StreamGeometry DinoLimbGeometry(Point a, Point b, Point c, double widthA, double widthB, double widthC)
    {
        // Tapered two-segment capsule: joint discs bridged by quads, filled as one unioned
        // silhouette so there are no seams or joint gaps between the segments. Nonzero winding
        // ensures the overlapping sub-figures merge into a solid shape (EvenOdd would punch
        // holes at every joint).
        var g = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = g.Open())
        {
            DinoAddCapsule(ctx, a, b, widthA, widthB);
            DinoAddCapsule(ctx, b, c, widthB, widthC);
            DinoAddDisc(ctx, a, widthA);
            DinoAddDisc(ctx, b, widthB);
            DinoAddDisc(ctx, c, widthC);
        }
        g.Freeze();
        return g;
    }

    static void DinoAddDisc(StreamGeometryContext ctx, Point p, double r)
    {
        // Wound in the SAME direction as DinoAddCapsule's quad so the Nonzero fill unions the
        // disc with the capsule (an opposite winding would cancel and punch a hole at joints).
        ctx.BeginFigure(new Point(p.X + r, p.Y), true, true);
        ctx.ArcTo(new Point(p.X, p.Y - r), new Size(r, r), 0, false, SweepDirection.Counterclockwise, true, true);
        ctx.ArcTo(new Point(p.X - r, p.Y), new Size(r, r), 0, false, SweepDirection.Counterclockwise, true, true);
        ctx.ArcTo(new Point(p.X, p.Y + r), new Size(r, r), 0, false, SweepDirection.Counterclockwise, true, true);
        ctx.ArcTo(new Point(p.X + r, p.Y), new Size(r, r), 0, false, SweepDirection.Counterclockwise, true, true);
    }

    static void DinoAddCapsule(StreamGeometryContext ctx, Point a, Point b, double ra, double rb)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-4) return;
        double nx = -dy / len, ny = dx / len;
        ctx.BeginFigure(new Point(a.X + nx * ra, a.Y + ny * ra), true, true);
        ctx.LineTo(new Point(b.X + nx * rb, b.Y + ny * rb), true, true);
        ctx.LineTo(new Point(b.X - nx * rb, b.Y - ny * rb), true, true);
        ctx.LineTo(new Point(a.X - nx * ra, a.Y - ny * ra), true, true);
    }

    static LinearGradientBrush DinoGradient(string a, string b, double angle)
    {
        var br = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(a),
            (Color)ColorConverter.ConvertFromString(b), angle);
        br.Freeze();
        return br;
    }

    static Point Lerp(Point a, Point b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    void DrawDinoPlayer(DrawingContext dc)
    {
        // Crash shake: brief decaying offset right after the collision.
        double shakeX = 0, shakeY = 0;
        if (_dinoShake > 0 && _dinoFlashUntilUtc != default)
        {
            double msSince = (DateTime.UtcNow - _dinoFlashUntilUtc).TotalMilliseconds;
            if (msSince < 220)
            {
                shakeX = Math.Sin(msSince / 9.0) * 2.4 * _dinoShake;
                shakeY = Math.Cos(msSince / 7.0) * 1.6 * _dinoShake;
            }
        }

        double x = DinoPlayerX + shakeX;
        double blend = _dinoDuckBlend;
        double standingTop = DinoGroundY - DinoPlayerHeight;
        double lift = Math.Max(0, standingTop - _dinoPlayerY);

        DinoPose pose = BuildDinoPose(x, blend, lift);

        // --- Ground contact shadow: squashes and fades with jump height, sits on the ground ---
        if (pose.GoodPose)
        {
            double k = Math.Clamp(1 - lift / 78.0, 0.28, 1);
            var sb = new SolidColorBrush(Color.FromArgb((byte)(72 * k), 0, 0, 0));
            sb.Freeze();
            double sx = pose.Ducking ? x + 30 : x + 22;
            double sw = pose.Ducking ? 22 * k + 6 : 15 * k + 6;
            dc.DrawEllipse(sb, null, new Point(sx, DinoGroundY + 1.4), sw, 3.0 * k + 1);
        }

        // --- Palette: stylized 2.5D character (brown hair, light t-shirt w/ emblem, dark pants, orange/red sneakers) ---
        var farPants = DinoGradient("#232735", "#171A24", 90);      // rear leg: deeper indigo
        var farShoe = DinoGradient("#BA3922", "#8E2816", 90);
        var nearPants = DinoGradient("#343A4E", "#1F2432", 90);     // front leg: crisp charcoal-indigo
        var nearShoe = DinoGradient("#F45D3A", "#C9351E", 90);      // vibrant orange/red sneaker
        var farSkin = DinoGradient("#D79A73", "#B97C58", 90);
        var nearSkin = DinoGradient("#F7C9A6", "#DF9D74", 90);
        var farSleeve = DinoGradient("#C7CEDB", "#A7B0C0", 90);
        var nearSleeve = DinoGradient("#F5F7FB", "#D2D8E4", 90);
        var torsoBrush = DinoGradient("#F8F9FC", "#D1D6E3", 0);     // light t-shirt
        var torsoGeo = DinoTorsoGeometry(pose);

        // Far leg + far arm behind the torso — mirrored horizontally so the runner faces and
        // sprints FORWARD (to the RIGHT, toward incoming obstacles), with subtle squash & stretch.
        double pivotX = x + DinoPlayerWidth * 0.5;
        double footAnchorY = DinoGroundY - lift;
        dc.PushTransform(new ScaleTransform(-_dinoScaleX, _dinoScaleY, pivotX, footAnchorY));

        DrawDinoLeg(dc, pose.Pelvis, pose.KneeBack, pose.FootBack, farPants, farShoe, false);
        DrawDinoArm(dc, pose.Chest, pose.ElbowBack, pose.HandBack, farSkin, farSleeve, false);

        // Torso (light t-shirt + subtle emblem + dark belt/waist), neck and head
        dc.DrawGeometry(torsoBrush, null, torsoGeo);
        DrawDinoTorsoSkin(dc, pose);
        DrawDinoHead(dc, pose);

        // Near leg + near arm in front
        DrawDinoLeg(dc, pose.Pelvis, pose.KneeFront, pose.FootFront, nearPants, nearShoe, true);
        DrawDinoArm(dc, pose.Chest, pose.ElbowFront, pose.HandFront, nearSkin, nearSleeve, true);

        dc.Pop();
    }

    /// <summary>Builds the well-proportioned stylized runner pose (run / idle / jump / duck / KO).</summary>
    DinoPose BuildDinoPose(double x, double blend, double lift)
    {
        double footBaseY = DinoGroundY - lift;

        // Well-proportioned stylized silhouette (compact body, expressive head):
        // thigh 12.5, shin 12.5, torso 20, head radius 9.8.
        const double thigh = 12.5, shin = 12.5, torsoH = 20, headR = 9.8;
        double hipToGround = thigh + shin;

        if (_dinoGameOver)
        {
            double lean = 52 * Math.PI / 180.0;
            Point koPelvis = new(x + 17, DinoGroundY - 10.5);
            Point koChest = new(koPelvis.X + Math.Sin(lean) * torsoH, koPelvis.Y - Math.Cos(lean) * torsoH);
            Point koHead = new(koChest.X + Math.Sin(lean) * (headR + 1.5), koChest.Y - Math.Cos(lean) * (headR + 1.5));
            Point koKneeA = new(koPelvis.X + 12.5, DinoGroundY - 10.5);
            Point koFootA = new(koPelvis.X + 25.0, DinoGroundY - 2.0);
            Point koKneeB = new(koPelvis.X + 10.5, DinoGroundY - 7.0);
            Point koFootB = new(koPelvis.X + 22.0, DinoGroundY - 1.5);
            Point koElbowA = new(koChest.X + 5.0, koChest.Y + 6.0);
            Point koHandA = new(koElbowA.X + 2.5, DinoGroundY - 2.8);
            Point koElbowB = new(koChest.X + 2.2, koChest.Y + 7.2);
            Point koHandB = new(koElbowB.X + 1.2, DinoGroundY - 2.2);
            return new DinoPose
            {
                Pelvis = koPelvis,
                Chest = koChest,
                Head = koHead,
                TorsoWidth = 15.5,
                KneeFront = koKneeA, FootFront = koFootA,
                KneeBack = koKneeB, FootBack = koFootB,
                ElbowFront = koElbowA, HandFront = koHandA,
                ElbowBack = koElbowB, HandBack = koHandB,
                Airborne = false,
                GoodPose = false,
                GameOver = true
            };
        }

        if (blend > 0.55)
        {
            // ---- Low slide / crouch: sleek aerodynamic duck pose keeping head well under 30px ----
            Point duckPelvis = new(x + 21, footBaseY - 8.5);
            Point duckChest = new(duckPelvis.X - 6.5, duckPelvis.Y - 7.0);
            Point duckHead = new(duckChest.X - 7.0, duckChest.Y - 6.0);
            Point duckKneeFront = new(duckPelvis.X + 12, footBaseY - 8.0);
            Point duckFootFront = new(duckPelvis.X + 25, footBaseY - 2.0);
            Point duckKneeBack = new(duckPelvis.X + 9.5, footBaseY - 4.8);
            Point duckFootBack = new(duckPelvis.X + 21.5, footBaseY - 1.5);
            Point duckElbowFront = new(duckChest.X + 7.5, duckChest.Y + 3.5);
            Point duckHandFront = new(duckElbowFront.X + 8.0, duckElbowFront.Y + 2.5);
            Point duckElbowBack = new(duckChest.X + 6.5, duckChest.Y + 6.5);
            Point duckHandBack = new(duckElbowBack.X + 8.5, duckElbowBack.Y + 1.5);
            return new DinoPose
            {
                Pelvis = duckPelvis,
                Chest = duckChest,
                Head = duckHead,
                TorsoWidth = 15.5,
                KneeFront = duckKneeFront, FootFront = duckFootFront,
                KneeBack = duckKneeBack, FootBack = duckFootBack,
                ElbowFront = duckElbowFront, HandFront = duckHandFront,
                ElbowBack = duckElbowBack, HandBack = duckHandBack,
                Airborne = false,
                GoodPose = true,
                Ducking = true,
                Lift = lift
            };
        }

        if (_dinoJumped)
        {
            // ---- Dynamic jump pose: tucked lead knee, trail leg kicked back, arms up ----
            double up = Math.Clamp(-_dinoVelocityY / 675.0, -1, 1);
            Point jumpPelvis = new(x + 23, footBaseY - hipToGround - 1.2);
            Point jumpChest = new(jumpPelvis.X - 2.5, jumpPelvis.Y - torsoH + 0.5);
            Point jumpHead = new(jumpChest.X - 1.8 - up * 1.2, jumpChest.Y - headR - 2.8);
            Point jumpKneeFront = DinoAt(jumpPelvis, -56 - up * 8, thigh);
            Point jumpFootFront = DinoAt(jumpKneeFront, 20 + up * 10, shin);
            Point jumpKneeBack = DinoAt(jumpPelvis, 32 - up * 8, thigh);
            Point jumpFootBack = DinoAt(jumpKneeBack, 84 + up * 12, shin * 0.94);
            Point jumpElbowFront = DinoAt(jumpChest, -44 - up * 10, 10.5);
            Point jumpHandFront = DinoAt(jumpElbowFront, -98 - up * 14, 9.5);
            Point jumpElbowBack = DinoAt(jumpChest, 36 + up * 8, 10.5);
            Point jumpHandBack = DinoAt(jumpElbowBack, 92 + up * 12, 9.5);
            return new DinoPose
            {
                Pelvis = jumpPelvis,
                Chest = jumpChest,
                Head = jumpHead,
                TorsoWidth = 16.0,
                KneeFront = jumpKneeFront, FootFront = jumpFootFront,
                KneeBack = jumpKneeBack, FootBack = jumpFootBack,
                ElbowFront = jumpElbowFront, HandFront = jumpHandFront,
                ElbowBack = jumpElbowBack, HandBack = jumpHandBack,
                Airborne = true,
                GoodPose = true,
                Lift = lift
            };
        }

        // ---- Run cycle (relaxed idle breathing sway before the run starts) ----
        double phase = _dinoStarted ? _dinoRunFrame * 12.2 : _dinoTime * 2.2;
        double s = Math.Sin(phase);
        double c = Math.Cos(phase);
        double amp = _dinoStarted ? 1.0 : 0.0;
        double idleBreath = _dinoStarted ? 0.0 : Math.Sin(_dinoTime * 2.2) * 0.9;

        double bob = (0.5 - 0.5 * Math.Cos(phase * 2)) * 2.6 * amp + idleBreath;
        Point pelvis = new(x + 23, footBaseY - hipToGround - bob * 0.45);
        Point chest = new(pelvis.X - (amp > 0 ? 3.2 : 0.8), pelvis.Y - torsoH + 0.4 + bob * 0.35);
        Point head = new(chest.X - (amp > 0 ? 1.8 : 0.4) + amp * c * 0.5, chest.Y - headR - 2.8);

        double thighFront, thighBack, shinFront, shinBack;
        if (amp > 0)
        {
            thighFront = 38 * s;
            thighBack = -38 * s;
            shinFront = thighFront + 56 * Math.Max(0, -c) + 8;
            shinBack = thighBack + 56 * Math.Max(0, c) + 8;
        }
        else
        {
            thighFront = 9; shinFront = -4;
            thighBack = -8; shinBack = 4;
        }
        Point kneeFront = DinoAt(pelvis, thighFront, thigh);
        Point footFront = DinoAt(kneeFront, shinFront, shin);
        Point kneeBack = DinoAt(pelvis, thighBack, thigh);
        Point footBack = DinoAt(kneeBack, shinBack, shin);
        footFront = ClampFoot(footFront, footBaseY);
        footBack = ClampFoot(footBack, footBaseY);

        double armFront, armBack, forearmFront, forearmBack;
        if (amp > 0)
        {
            armFront = -36 * s - 4;
            armBack = 36 * s - 4;
            forearmFront = armFront - 62 - 16 * Math.Max(0, s);
            forearmBack = armBack - 62 - 16 * Math.Max(0, -s);
        }
        else
        {
            armFront = -10; forearmFront = -32;
            armBack = 10; forearmBack = -28;
        }
        Point elbowFront = DinoAt(chest, armFront, 10.5);
        Point handFront = DinoAt(elbowFront, forearmFront, 9.5);
        Point elbowBack = DinoAt(chest, armBack, 10.5);
        Point handBack = DinoAt(elbowBack, forearmBack, 9.5);

        return new DinoPose
        {
            Pelvis = pelvis,
            Chest = chest,
            Head = head,
            TorsoWidth = 16.0,
            KneeFront = kneeFront, FootFront = footFront,
            KneeBack = kneeBack, FootBack = footBack,
            ElbowFront = elbowFront, HandFront = handFront,
            ElbowBack = elbowBack, HandBack = handBack,
            Airborne = false,
            GoodPose = true,
            Lift = lift
        };
    }

    static Point ClampFoot(Point foot, double groundY)
    {
        return foot.Y > groundY - 2.0 ? new Point(foot.X, groundY - 2.0) : foot;
    }

    static StreamGeometry DinoTorsoGeometry(DinoPose pose)
    {
        Point a = pose.Pelvis;
        Point b = pose.Chest;
        double halfW = pose.TorsoWidth * 0.5;
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            DinoAddCapsule(ctx, a, b, halfW - 1.2, halfW + 1.4);
            DinoAddDisc(ctx, a, halfW - 1.2);
            DinoAddDisc(ctx, b, halfW + 1.4);
        }
        geo.Freeze();
        return geo;
    }

    void DrawDinoTorsoSkin(DrawingContext dc, DinoPose pose)
    {
        Point a = pose.Pelvis, b = pose.Chest;
        double halfW = pose.TorsoWidth * 0.5;
        Point p0 = Lerp(a, b, 0.12);
        Point p1 = Lerp(a, b, 0.92);

        // Subtle side shadow + crisp left highlight on the light t-shirt.
        var shade = new Pen(Br("#BAC1D0"), 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawLine(shade, new Point(p0.X + halfW - 2.0, p0.Y), new Point(p1.X + halfW - 1.2, p1.Y));
        var rim = new Pen(Br("#FFFFFF"), 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawLine(rim, new Point(p0.X - halfW + 2.0, p0.Y), new Point(p1.X - halfW + 0.8, p1.Y));

        // Crew-neck collar accent.
        dc.DrawLine(new Pen(Br("#B9C0CE"), 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(b.X - 4.4, b.Y - 4.5), new Point(b.X + 4.4, b.Y - 4.5));

        // Subtle orange/red emblem on the chest of the light t-shirt.
        Point em = Lerp(a, b, 0.62);
        var emblemGeo = new StreamGeometry();
        using (var ctx = emblemGeo.Open())
        {
            ctx.BeginFigure(new Point(em.X - 2.8, em.Y - 2.6), true, true);
            ctx.LineTo(new Point(em.X + 0.4, em.Y - 1.2), true, true);
            ctx.LineTo(new Point(em.X + 2.2, em.Y + 1.2), true, true);
            ctx.LineTo(new Point(em.X - 1.0, em.Y + 2.6), true, true);
            ctx.LineTo(new Point(em.X - 3.6, em.Y + 0.4), true, true);
        }
        emblemGeo.Freeze();
        dc.DrawGeometry(Br("#F05A38"), null, emblemGeo);
        dc.DrawEllipse(Br("#FFFFFF"), null, new Point(em.X - 1.1, em.Y + 0.1), 0.9, 0.9);

        // Dark pants waistband covering the hips.
        double sx = pose.Pelvis.X, sy = pose.Pelvis.Y;
        var waist = DinoGradient("#343A4E", "#1B1F2B", 90);
        dc.DrawRoundedRectangle(waist, null, new Rect(sx - halfW + 0.2, sy - 3.0, halfW * 2 - 0.4, 8.2), 3.6, 3.6);
    }

    void DrawDinoLeg(DrawingContext dc, Point hip, Point knee, Point foot, Brush pants, Brush sneaker, bool near)
    {
        var leg = DinoLimbGeometry(hip, knee, foot, 5.8, 4.6, 3.7);
        dc.DrawGeometry(pants, null, leg);

        // Subtle denim/pant highlight on near leg.
        if (near)
        {
            var hi = new Pen(Br("#4A526D"), 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(hi, Lerp(hip, knee, 0.16), Lerp(hip, knee, 0.80));
            dc.DrawLine(hi, Lerp(knee, foot, 0.16), Lerp(knee, foot, 0.65));
        }

        // Orange/red athletic sneaker with crisp white midsole and dark outsole.
        double fx = foot.X, fy = foot.Y;
        var shoeGeo = new StreamGeometry();
        using (var ctx = shoeGeo.Open())
        {
            ctx.BeginFigure(new Point(fx - 2.6, fy - 4.0), true, true);
            ctx.LineTo(new Point(fx + 3.8, fy - 3.0), true, true);
            ctx.LineTo(new Point(fx + 4.4, fy + 1.4), true, true);
            ctx.LineTo(new Point(fx - 8.2, fy + 1.4), true, true);
            ctx.LineTo(new Point(fx - 7.8, fy - 0.8), true, true);
            ctx.LineTo(new Point(fx - 2.6, fy - 4.0), true, true);
        }
        shoeGeo.Freeze();
        dc.DrawGeometry(sneaker, new Pen(Br("#14161D"), 0.85) { LineJoin = PenLineJoin.Round }, shoeGeo);

        // White midsole & outsole trim
        dc.DrawLine(new Pen(Br("#FFFFFF"), 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(fx - 7.8, fy + 1.0), new Point(fx + 4.1, fy + 1.0));
        dc.DrawLine(new Pen(Br("#161820"), 1.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
            new Point(fx - 7.8, fy + 2.0), new Point(fx + 4.1, fy + 2.0));
        // Tiny white lace stripe
        if (near)
        {
            dc.DrawLine(new Pen(Br("#FFFFFF"), 0.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                new Point(fx - 4.0, fy - 2.0), new Point(fx - 1.6, fy - 1.3));
        }
    }

    void DrawDinoArm(DrawingContext dc, Point shoulder, Point elbow, Point hand, Brush skin, Brush sleeve, bool near)
    {
        // Forearm + upper arm in warm skin tone.
        var arm = DinoLimbGeometry(shoulder, elbow, hand, 4.1, 3.4, 2.9);
        dc.DrawGeometry(skin, null, arm);
        dc.DrawEllipse(skin, null, hand, 3.1, 3.1);

        // Short light t-shirt sleeve over the upper portion of the arm.
        Point sleeveEnd = Lerp(shoulder, elbow, 0.62);
        var sleeveGeo = DinoBodyGeometry(shoulder, sleeveEnd, 5.1, 4.6);
        dc.DrawGeometry(sleeve, null, sleeveGeo);

        if (near)
        {
            var rim = new Pen(Br("#FFFFFF"), 0.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(rim, Lerp(shoulder, sleeveEnd, 0.15), Lerp(shoulder, sleeveEnd, 0.85));
        }
    }

    void DrawDinoHead(DrawingContext dc, DinoPose pose)
    {
        double hx = pose.Head.X, hy = pose.Head.Y;
        const double r = 9.8;

        // Neck in warm skin tone.
        var neck = DinoBodyGeometry(pose.Chest, new Point(hx + 1.0, hy + r - 2.0), 4.0, 3.3);
        dc.DrawGeometry(DinoGradient("#E9B28A", "#C98D67", 0), null, neck);

        // Head with soft radial shading.
        var faceBrush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.32, 0.28),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.78,
            RadiusY = 0.78
        };
        faceBrush.GradientStops.Add(new GradientStop(Color.FromRgb(252, 214, 184), 0.0));
        faceBrush.GradientStops.Add(new GradientStop(Color.FromRgb(240, 190, 152), 0.55));
        faceBrush.GradientStops.Add(new GradientStop(Color.FromRgb(206, 146, 108), 1.0));
        faceBrush.Freeze();
        dc.DrawEllipse(faceBrush, null, new Point(hx, hy), r, r * 1.02);

        // Ear
        dc.DrawEllipse(Br("#E3A780"), null, new Point(hx + 2.8, hy + 1.5), 2.1, 2.6);

        // Stylized brown hair with dynamic swept-back tufts.
        var hair = new StreamGeometry();
        using (var ctx = hair.Open())
        {
            ctx.BeginFigure(new Point(hx - r + 1.0, hy - 1.2), true, true);
            ctx.QuadraticBezierTo(new Point(hx - r - 1.8, hy - 6.8), new Point(hx - 2.6, hy - r - 1.2), true, true);
            ctx.QuadraticBezierTo(new Point(hx + 5.2, hy - r - 2.4), new Point(hx + r + 1.2, hy - 4.4), true, true);
            ctx.LineTo(new Point(hx + r + 3.2, hy - 0.8), true, true); // rear wind-swept tuft
            ctx.LineTo(new Point(hx + r + 0.6, hy + 2.4), true, true);
            ctx.LineTo(new Point(hx + 4.8, hy + 1.2), true, true);
            ctx.LineTo(new Point(hx + 3.0, hy - 2.8), true, true);
            ctx.QuadraticBezierTo(new Point(hx - 1.8, hy - 4.4), new Point(hx - r + 1.4, hy - 1.2), true, true);
        }
        hair.Freeze();
        dc.DrawGeometry(DinoGradient("#7A4B2A", "#442716", 90), null, hair);

        // Hair highlight sweep
        var hairHi = new Pen(Br("#9B6842"), 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawLine(hairHi, new Point(hx - 4.2, hy - r + 1.4), new Point(hx + 3.4, hy - r + 0.8));

        // Subtle rosy cheek
        var cheek = new SolidColorBrush(Color.FromArgb(65, 232, 118, 98));
        cheek.Freeze();
        dc.DrawEllipse(cheek, null, new Point(hx - 3.6, hy + 3.4), 2.3, 1.4);

        // Face (facing left = direction of travel).
        if (pose.GameOver)
        {
            var shut = new Pen(Br("#2B1A12"), 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(shut, new Point(hx - 6.0, hy + 0.8), new Point(hx - 2.8, hy + 2.1));
            dc.DrawLine(shut, new Point(hx - 0.8, hy + 1.8), new Point(hx + 1.8, hy + 0.6));
            dc.DrawLine(new Pen(Br("#2B1A12"), 1.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                new Point(hx - 4.8, hy + 5.2), new Point(hx - 1.6, hy + 4.8));
        }
        else
        {
            bool blinking = _dinoBlink && !_dinoStarted;
            if (blinking)
            {
                dc.DrawLine(new Pen(Br("#2B1A12"), 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    new Point(hx - 5.4, hy + 1.3), new Point(hx - 2.2, hy + 1.3));
            }
            else
            {
                // White sclera + dark pupil + specular dot for lively character look.
                dc.DrawEllipse(Br("#FFFFFF"), null, new Point(hx - 3.8, hy + 1.1), 2.3, 2.5);
                dc.DrawEllipse(Br("#1E1A18"), null, new Point(hx - 4.3, hy + 1.2), 1.3, 1.6);
                dc.DrawEllipse(Br("#FFFFFF"), null, new Point(hx - 4.8, hy + 0.4), 0.55, 0.55);
            }
            // Expressive brown eyebrow
            dc.DrawLine(new Pen(Br("#4A2D1A"), 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                new Point(hx - 6.2, hy - 1.6), new Point(hx - 1.8, hy - 1.0));
            // Small nose
            dc.DrawEllipse(Br("#D6956E"), null, new Point(hx - 8.8, hy + 2.6), 1.1, 1.2);
            // Mouth
            if (pose.Ducking)
                dc.DrawEllipse(Br("#4B281E"), null, new Point(hx - 3.8, hy + 5.4), 1.3, 1.1);
            else
                dc.DrawLine(new Pen(Br("#5E3225"), 1.25) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    new Point(hx - 5.4, hy + 5.2), new Point(hx - 2.0, hy + 5.5));
        }
    }

    void DrawDinoSparksAndPopups(DrawingContext dc)
    {
        foreach (var s in _dinoSparks)
        {
            double k = Math.Clamp(1.0 - s.Age / s.Life, 0, 1);
            var br = new SolidColorBrush(Color.FromArgb((byte)(k * 235), s.Color.R, s.Color.G, s.Color.B));
            br.Freeze();
            double r = s.Size * (0.45 + 0.55 * k);
            dc.DrawEllipse(br, null, new Point(s.X, s.Y), r, r);
        }

        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var p in _dinoPopups)
        {
            double k = Math.Clamp(1.0 - p.Age / p.Life, 0, 1);
            var br = new SolidColorBrush(Color.FromArgb((byte)(k * 255), p.Color.R, p.Color.G, p.Color.B));
            br.Freeze();
            var text = new FormattedText(p.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, 12.5, br, dpi);
            dc.DrawText(text, new Point(p.X - text.Width * 0.5, p.Y - text.Height * 0.5));
        }

        // Brief tactile impact flash on collision.
        if (_dinoImpactFlashUntilUtc != default)
        {
            double msLeft = (_dinoImpactFlashUntilUtc - DateTime.UtcNow).TotalMilliseconds;
            if (msLeft > 0)
            {
                double k = Math.Clamp(msLeft / 170.0, 0, 1);
                var flash = new SolidColorBrush(Color.FromArgb((byte)(k * 85), 255, 210, 195));
                flash.Freeze();
                dc.DrawRectangle(flash, null, new Rect(0, 0, _dinoWidth, DinoGameHeight));
            }
        }
    }

    void DrawDinoOverlayShade(DrawingContext dc)
    {
        // READY / PAUSED / GAME OVER scrim so the centred overlay reads clearly over the scene.
        bool paused = _dinoPaused && !_dinoGameOver && _dinoStarted;
        bool ready = !_dinoStarted && !_dinoGameOver;
        if (!_dinoGameOver && !paused && !ready) return;
        byte alpha = _dinoGameOver ? (byte)150 : (byte)112;
        var scrim = new SolidColorBrush(Color.FromArgb(alpha, 13, 14, 17));
        scrim.Freeze();
        dc.DrawRectangle(scrim, null, new Rect(0, 0, _dinoWidth, DinoGameHeight));

        if (ready || paused)
        {
            // Clean matte chip behind READY / PAUSED. Only draw the "||" bars on PAUSED (never READY).
            var chip = new SolidColorBrush(Color.FromArgb(232, 13, 14, 17));
            chip.Freeze();
            double chipW = paused ? 148 : 118;
            var r = new Rect(_dinoWidth / 2 - chipW / 2, 37, chipW, 38);
            dc.DrawRoundedRectangle(chip, new Pen(Br("#2E313B"), 1.2), r, 19, 19);
            if (paused)
            {
                dc.DrawRoundedRectangle(Br("#FFFFFF"), null, new Rect(r.X + 18, r.Y + 13, 3.8, 12), 1.4, 1.4);
                dc.DrawRoundedRectangle(Br("#FFFFFF"), null, new Rect(r.X + 24.5, r.Y + 13, 3.8, 12), 1.4, 1.4);
            }
        }
    }

    /// <summary>Overlay button action: Start (READY), Resume (PAUSED) or Play Again (GAME OVER).</summary>
    void DinoOverlayAction_Click(object sender, RoutedEventArgs e)
    {
        if (!_dinoStarted || _dinoGameOver)
        {
            // Start / Play Again: full reset (obstacles cleared, score 00000, HI kept), auto-pin,
            // focus the canvas and launch straight into gameplay.
            BeginDinoRunFromGate();
        }
        else if (_dinoPaused)
        {
            InitializeDino();
            _dinoPaused = false;
            _dinoLastTickTimestamp = Stopwatch.GetTimestamp();
            _dinoAccumulator = 0;
            UpdateDinoHud();
            RenderDinoFrame();
            DinoGameSurface?.Focus();
        }
    }

    // =====================================================
    // Locally synthesised audio (no external files or network)
    // =====================================================
    enum DinoSound { Jump, Land, Score, Die }

    static byte[]? _dinoJumpWav, _dinoLandWav, _dinoScoreWav, _dinoDieWav;
    static readonly Dictionary<DinoSound, System.Media.SoundPlayer> _dinoPlayers = new();

    void PlayDinoSound(DinoSound sound)
    {
        // Mute applies only to the game's own SFX (never system/app sounds).
        if (_dinoMuted) return;
        try
        {
            if (!_dinoPlayers.TryGetValue(sound, out var player))
            {
                byte[] wav = sound switch
                {
                    DinoSound.Jump => _dinoJumpWav ??= BuildDinoWav(520, 760, 0.09, 0.30),
                    DinoSound.Land => _dinoLandWav ??= BuildDinoWav(220, 150, 0.06, 0.22),
                    DinoSound.Score => _dinoScoreWav ??= BuildDinoWav(880, 1320, 0.08, 0.20),
                    _ => _dinoDieWav ??= BuildDinoWav(320, 90, 0.34, 0.35)
                };
                // SoundPlayer keeps its internal copy once Load() completes; reuse instead of leaking.
                using var stream = new MemoryStream(wav, writable: false);
                player = new System.Media.SoundPlayer(stream);
                player.Load();
                _dinoPlayers[sound] = player;
            }
            player.Play();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceError($"Dino sound playback failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Builds a tiny mono 16-bit PCM WAV in memory (fade + square-ish sweep) so the game
    /// has its own jump/land/score/die sounds with zero external dependencies.
    /// </summary>
    static byte[] BuildDinoWav(double startHz, double endHz, double seconds, double amplitude)
    {
        const int sampleRate = 22050;
        int count = Math.Max(1, (int)(sampleRate * seconds));
        int dataBytes = count * 2;
        using var mem = new MemoryStream();
        using var bw = new BinaryWriter(mem, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);

        for (int i = 0; i < count; i++)
        {
            double t = (double)i / sampleRate;
            double frac = (double)i / count;
            double freq = startHz + (endHz - startHz) * frac;
            double phase = 2 * Math.PI * freq * t;
            // Mix a square-ish wave with a sine so it reads as a retro chirp.
            double wave = Math.Sign(Math.Sin(phase)) * 0.55 + Math.Sin(phase) * 0.45;
            double envelope = Math.Min(1, frac * 20) * Math.Max(0, 1 - frac * frac);
            short sample = (short)(Math.Clamp(wave * envelope * amplitude, -1, 1) * short.MaxValue);
            bw.Write(sample);
        }
        bw.Flush();
        return mem.ToArray();
    }

    void DinoGame_SurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!DinoTabActive) return;
        // Preview tunnel: do NOT swallow clicks that land on an overlay Button (Start /
        // Play Again / Resume) — let the Button handle its own Click. Only take focus for
        // plain clicks on the playfield.
        if (e.OriginalSource is DependencyObject src && IsInsideInteractiveControl(src)) return;
        DinoGameSurface?.Focus();
        e.Handled = true;
    }
}
