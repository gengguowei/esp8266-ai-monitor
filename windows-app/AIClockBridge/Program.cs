using System.Text;
using System.Text.Json;

namespace AIClockBridge;

// Entry point. Tray only, plus the HTTP server the ESP8266 polls.
// The Mac app is an older Claude/Codex port and does not serve Gemini.
// Headless smoke test for the petdex -> GIF -> device pipeline (same code the
// pet picker window uses): AIClockBridge --test-pet <slug> <claude|codex> <host>
static class Program
{
    const int Port = 8765;

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--bilibili-login"))
        {
            ApplicationConfiguration.Initialize();
            var sessions = new BilibiliSessionStore();
            using var monitor = new BilibiliMonitor(sessionStore: sessions);
            using var browser = new BilibiliBrowserForm(monitor, sessions, hideOnClose: false);
            monitor.VideoBrowser = browser;
            Application.Run(browser);
            return;
        }
        if (args.Length >= 3 && args[0] == "--test-pet")
        {
            Environment.Exit(TestPet(args).GetAwaiter().GetResult());
            return;
        }

        ApplicationConfiguration.Initialize();

        // One bridge per logon session. Without this, a second launch quietly
        // fights the first over port 8765 and over the CH340 serial port - and
        // "launch it twice" stops being rare once the app starts itself at
        // logon and the user then double-clicks it out of habit.
        using var instanceLock = new Mutex(initiallyOwned: true,
            @"Local\AIClockBridge.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Silent for the logon copy: never pop a dialog at a user who is
            // not looking at the screen yet.
            if (!args.Contains(AutoStart.AutoStartFlag))
                MessageBox.Show("AI Clock Bridge 已经在运行了，看一下托盘图标。",
                    "AI Clock Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // A tray app that dies leaves nothing behind but a missing icon, so
        // capture the last words. Registered before anything else can throw.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Write($"[fatal] {e.ExceptionObject}");
        Application.ThreadException += (_, e) =>
            Log.Write($"[fatal:ui] {e.Exception}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write($"[fatal:task] {e.Exception}");
            e.SetObserved();
        };
        Log.Write($"[bridge] starting {Environment.ProcessPath}"
                  + $" args=[{string.Join(' ', args)}] proxy={SystemProxy.Describe()}");

        // Releases live in versioned folders, so an upgrade moves the exe out
        // from under an existing Run entry. Repoint it at this build.
        AutoStart.SelfHeal();

        using var service = new StatusService();
        var usage = new UsageFetcher();
        service.Usage = usage;
        var stockMonitor = new StockMonitor();
        stockMonitor.Start();
        var upSessions = new BilibiliSessionStore();
        using var upMonitor = new BilibiliMonitor(sessionStore: upSessions);
        using var upBrowser = new BilibiliBrowserForm(upMonitor, upSessions);
        upMonitor.VideoBrowser = upBrowser;
        upMonitor.Start();
        using var screenPower = new WindowsScreenPowerController();
        service.ScreenOnProvider = () => screenPower.ScreenOn;
        using var serialLink = new SerialLink(service, stockMonitor, upMonitor);
        DeviceClient.Serial = serialLink;
        serialLink.Start();

        AgentHooks.RefreshIfInstalled(Port);
        service.OnUrgentChange = () =>
        {
            serialLink.NotifyUrgentStatus();
            if (!serialLink.IsLinked)
                _ = DeviceClient.PushStatusOverWifi(service.Snapshot().ToJson());
        };
        service.StartWatchers();

        var server = new MiniHttpServer(Port,
            routes: new()
            {
                ["/"] = () => service.Snapshot().ToJson(),
                ["/status"] = () => service.Snapshot().ToJson(),
                ["/stock"] = () => stockMonitor.ToJson(),
                ["/up"] = () => { _ = upMonitor.Activate(); return upMonitor.ToJson(); },
            },
            binaryRoutes: new()
            {
                ["/stock/names.raw"] = () => stockMonitor.NamesRgb565,
                ["/up/screen.raw"] = () => upMonitor.RawScreen(),
            },
            postRoutes: new()
            {
                ["/hook/codex"] = body => service.IngestHookPayload("codex", body),
                ["/hook/grok"] = body => service.IngestHookPayload("grok", body),
                ["/hook/gemini"] = body => service.IngestHookPayload("gemini", body),
                // Grok / Codex hooks push lifecycle events here:
                // curl -d '{"agent":"grok","event":"PreToolUse"}' http://127.0.0.1:8765/event
                ["/event"] = body =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("agent", out var agent)
                            && root.TryGetProperty("event", out var ev)
                            && agent.ValueKind == JsonValueKind.String
                            && ev.ValueKind == JsonValueKind.String)
                        {
                            string message = null;
                            if (root.TryGetProperty("message", out var msg)
                                && msg.ValueKind == JsonValueKind.String)
                                message = msg.GetString();
                            string sessionId = null;
                            if (root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
                                sessionId = sid.GetString();
                            string toolName = null;
                            if (root.TryGetProperty("tool_name", out var tn) && tn.ValueKind == JsonValueKind.String)
                                toolName = tn.GetString();
                            bool? requiresApproval = null;
                            if (root.TryGetProperty("requires_approval", out var ra)
                                && (ra.ValueKind == JsonValueKind.True || ra.ValueKind == JsonValueKind.False))
                                requiresApproval = ra.GetBoolean();
                            service.RecordEvent(agent.GetString(), ev.GetString(), message, sessionId, toolName, requiresApproval);
                            return Encoding.UTF8.GetBytes("{\"ok\":true}");
                        }
                    }
                    catch
                    {
                        // malformed body
                    }
                    return Encoding.UTF8.GetBytes("{\"ok\":false}");
                },
            },
            allowPost: (_, ip) => ip is "127.0.0.1" or "::1");
        // Passive discovery: the clock polls us, so its source IP identifies it.
        // Remember it (for auto-pairing / DHCP-change self-healing) and adopt it
        // outright when no device is configured yet.
        server.OnRequest = (path, ip) =>
        {
            if (path != "/status" && path != "/stock" && path != "/up") return;
            if (ip == "127.0.0.1" || ip == "::1" || ip.Length == 0) return;
            DeviceClient.DevicePollAt = DateTime.UtcNow;
            DeviceClient.LastSeenIp = ip;
            if (DeviceClient.Host.Length == 0) DeviceClient.Host = ip;
        };
        // Active fallback for when the passive route can't fire at all (fresh /
        // erased device knows no bridge host, so it never polls anyone): if the
        // device stays silent, find it ourselves and hand it our address.
        using var pairingWatchdog = new System.Threading.Timer(
            _ => _ = DeviceClient.HealPairingIfNeeded(Port), null,
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

        // At logon the network stack is often not up yet. A one-shot bind
        // failure used to mean no LAN bridge at all until the user restarted the
        // app by hand (USB still worked, because SerialLink reconnects itself) -
        // barely visible when you launch by hand, routine when you autostart.
        // Start() builds a fresh TcpListener each call, so retrying is safe.
        var bindLock = new object();
        var bound = false;
        System.Threading.Timer bindRetry = null;
        void TryBind()
        {
            lock (bindLock)
            {
                if (bound) return;
                try
                {
                    server.Start();
                    bound = true;
                    Log.Write($"[bridge] serving /status on 0.0.0.0:{Port}");
                    bindRetry?.Change(Timeout.Infinite, Timeout.Infinite);
                }
                catch (Exception e)
                {
                    Log.Write($"[bridge] port {Port} unavailable: {e.Message}");
                }
            }
        }
        TryBind();
        if (!bound)
            bindRetry = new System.Threading.Timer(_ => TryBind(), null,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
        using var bindRetryHandle = bindRetry;

        var context = new TrayAppContext(
            service, usage, stockMonitor, upMonitor, screenPower, Port, upBrowser);
        usage.StartAutoRefresh();
        Application.Run(context);
    }

    static async Task<int> TestPet(string[] args)
    {
        var slug = args[1];
        var slot = args[2];
        if (args.Length >= 4) DeviceClient.Host = args[3];
        var (w, h) = slot == "claude" ? (111, 120) : (120, 120); // gemini uses the codex-sized frame
        var state = PetdexService.States.First(s => s.Id == "running");
        try
        {
            var pets = await PetdexService.LoadManifest();
            var pet = pets.FirstOrDefault(p => p.Slug == slug);
            if (pet == null)
            {
                Console.WriteLine("manifest load failed or slug not found");
                return 1;
            }
            Console.WriteLine($"pet: {pet.DisplayName} {pet.SpritesheetUrl}");
            using var sheet = await PetdexService.DownloadSpritesheet(pet);
            Console.WriteLine($"sheet: {sheet.Width}x{sheet.Height}");
            var gif = PetdexService.BuildGif(sheet, state, w, h);
            if (gif == null)
            {
                Console.WriteLine("gif build failed");
                return 1;
            }
            Console.WriteLine($"gif: {gif.Length} bytes, uploading to {DeviceClient.Host} slot {slot}...");
            await DeviceClient.UploadGif(gif, slot);
            Console.WriteLine("upload ok");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine($"failed: {e.Message}");
            return 1;
        }
    }
}
