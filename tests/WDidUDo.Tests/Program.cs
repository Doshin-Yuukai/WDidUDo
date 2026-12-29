using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using WDidUDo.Core;
using WDidUDo.Native;
using WDidUDo.Server;

int passed = 0;
int failed = 0;

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception($"ASSERTION FAILED: {message}");
}

async Task RunTest(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

// 1. SOCD Resolver — all 9 numpad directions & all 3 SOCD modes
await RunTest("SOCD Neutral (GGST PC default: Up+Down=5, Left+Right=5)", () =>
{
    Assert(SocdResolver.Resolve(false, false, false, false, 0, 0, 0, 0, SocdMode.Neutral) == 5, "Neutral should be 5");
    Assert(SocdResolver.Resolve(true,  false, true,  false, 1, 0, 2, 0, SocdMode.Neutral) == 1, "Left+Down should be 1");
    Assert(SocdResolver.Resolve(false, false, true,  false, 0, 0, 1, 0, SocdMode.Neutral) == 2, "Down should be 2");
    Assert(SocdResolver.Resolve(false, true,  true,  false, 0, 1, 2, 0, SocdMode.Neutral) == 3, "Right+Down should be 3");
    Assert(SocdResolver.Resolve(true,  false, false, false, 1, 0, 0, 0, SocdMode.Neutral) == 4, "Left should be 4");
    Assert(SocdResolver.Resolve(false, true,  false, false, 0, 1, 0, 0, SocdMode.Neutral) == 6, "Right should be 6");
    Assert(SocdResolver.Resolve(true,  false, false, true,  1, 0, 0, 2, SocdMode.Neutral) == 7, "Left+Up should be 7");
    Assert(SocdResolver.Resolve(false, false, false, true,  0, 0, 0, 1, SocdMode.Neutral) == 8, "Up should be 8");
    Assert(SocdResolver.Resolve(false, true,  false, true,  0, 1, 0, 2, SocdMode.Neutral) == 9, "Right+Up should be 9");

    Assert(SocdResolver.Resolve(false, false, true, true, 0, 0, 1, 2, SocdMode.Neutral) == 5, "Up+Down must be 5");
    Assert(SocdResolver.Resolve(true,  true,  false, false, 1, 2, 0, 0, SocdMode.Neutral) == 5, "Left+Right must be 5");
    Assert(SocdResolver.Resolve(true,  true,  true,  false, 1, 2, 3, 0, SocdMode.Neutral) == 2, "L+R+Down must be 2");
    Assert(SocdResolver.Resolve(false, true,  true,  true,  0, 1, 2, 3, SocdMode.Neutral) == 6, "U+D+Right must be 6");
    return Task.CompletedTask;
});

await RunTest("SOCD UpPriority & LastInput modes", () =>
{
    Assert(SocdResolver.Resolve(false, false, true, true, 0, 0, 1, 2, SocdMode.UpPriority) == 8, "UpPriority U+D must be 8");
    Assert(SocdResolver.Resolve(true,  true,  false, false, 1, 2, 0, 0, SocdMode.UpPriority) == 5, "UpPriority L+R must be 5");

    Assert(SocdResolver.Resolve(true, true, false, false, 10, 20, 0, 0, SocdMode.LastInput) == 6, "LastInput Right after Left must be 6");
    Assert(SocdResolver.Resolve(true, true, false, false, 30, 20, 0, 0, SocdMode.LastInput) == 4, "LastInput Left after Right must be 4");
    Assert(SocdResolver.Resolve(false, false, true, true, 0, 0, 50, 40, SocdMode.LastInput) == 2, "LastInput Down after Up must be 2");
    return Task.CompletedTask;
});

// 2. User's exact 13 default bindings + OS key-repeat deduplication + simultaneous chord
await RunTest("Default 13 user bindings & repeat dedup & Up+Down=5", () =>
{
    var cfg = new AppConfig();
    cfg.EnsureDefaults();
    using var engine = new InputStateEngine(cfg);

    int emitCount = 0;
    engine.StateChanged += _ => emitCount++;

    var expectedButtons = new (int vk, string action)[]
    {
        (0x55, ActionIds.P),     // U -> P
        (0x49, ActionIds.S),     // I -> S
        (0x4F, ActionIds.D),     // O -> D
        (0x50, ActionIds.RC),    // P -> RC
        (0x48, ActionIds.FD),    // H -> FD
        (0x4A, ActionIds.K),     // J -> K
        (0x4B, ActionIds.HS),    // K -> HS
        (0x4C, ActionIds.Dash),  // L -> Dash
        (0x08, ActionIds.Taunt), // Backspace -> Taunt
    };

    foreach (var (vk, action) in expectedButtons)
    {
        engine.HandleRawKey(vk, true);
        var snap = engine.GetSnapshot();
        Assert(snap.ActiveButtons.Contains(action), $"Expected VK 0x{vk:X2} to activate {action}");
        engine.HandleRawKey(vk, false);
        Assert(engine.GetSnapshot().ActiveButtons.Count == 0, $"Expected release of {action} to clear active buttons");
    }

    emitCount = 0;
    engine.HandleRawKey(0x53, true); // S (Down = 2)
    Assert(engine.GetSnapshot().Direction == 2, "S should output 2");
    engine.HandleRawKey(0x53, true); // OS key-repeat -> must NOT emit
    Assert(emitCount == 1, $"Key-repeat should not re-emit (emitCount={emitCount})");

    engine.HandleRawKey(0x44, true); // D (Right -> Down+Right = 3)
    Assert(engine.GetSnapshot().Direction == 3, "S+D should output 3");

    engine.HandleRawKey(0x20, true); // Space (Up -> Down+Up cancels to 0, Right remains -> 6)
    Assert(engine.GetSnapshot().Direction == 6, "S+Space+D with Neutral SOCD should output 6");

    engine.HandleRawKey(0x44, false); // Release D -> only S+Space held -> 5
    Assert(engine.GetSnapshot().Direction == 5, "S+Space with Neutral SOCD must output 5");

    engine.ResetPressedKeys();
    Assert(engine.GetSnapshot().Direction == 5 && engine.GetSnapshot().ActiveButtons.Count == 0, "ResetPressedKeys should clear state");
    return Task.CompletedTask;
});

// 3. Rebind capture workflow (Esc cancel notification + physical key capture + auto-timeout)
await RunTest("Interactive click-to-rebind capture, global Esc notify & auto-timeout", async () =>
{
    using var engine = new InputStateEngine(new AppConfig());
    BindingCaptureEvent? captured = null;
    int configEmitCount = 0;
    engine.BindingCaptured += ev => captured = ev;
    engine.ConfigChanged += _ => configEmitCount++;

    engine.BeginRebindCapture(ActionIds.Taunt);
    int beforeEscCount = configEmitCount;
    engine.HandleRawKey(0x1B, true); // Global Esc cancels
    Assert(engine.GetCapturingAction() is null && captured is null, "Esc should cancel capture");
    Assert(configEmitCount > beforeEscCount, "Global Esc cancel must emit ConfigChanged so Web Studio hides toast");
    Assert(engine.GetConfig().Bindings[ActionIds.Taunt] == 0x08, "Original Backspace binding must remain intact after Esc");

    engine.BeginRebindCapture(ActionIds.Taunt);
    engine.HandleRawKey(0xBA, true); // ';' OEM_1
    Assert(captured is not null && captured.ActionId == ActionIds.Taunt && captured.VirtualKey == 0xBA && captured.KeyLabel == ";", "Should capture ';' for Taunt");
    Assert(engine.GetConfig().Bindings[ActionIds.Taunt] == 0xBA, "Config should update Taunt to VK_OEM_1");

    // Auto-timeout test
    engine.BeginRebindCapture(ActionIds.P, timeoutMs: 520);
    Assert(engine.GetCapturingAction() == ActionIds.P, "Should enter capture mode for P");
    await Task.Delay(680);
    Assert(engine.GetCapturingAction() is null, "Rebind capture must auto-cancel after timeout expires");
});

// 4. Stuck-key self-healing & duplicate conflict diagnostics
await RunTest("Stuck-key self-healing PruneReleasedKeys & duplicate binding detection", () =>
{
    using var engine = new InputStateEngine(new AppConfig());
    engine.HandleRawKey(0x53, true); // S (Down)
    engine.HandleRawKey(0x49, true); // I (S button)
    Assert(engine.GetSnapshot().Direction == 2 && engine.GetSnapshot().ActiveButtons.Contains(ActionIds.S), "Both S and I should be held");

    // Simulate S being physically released during UAC / Win+L while I remains held
    int pruned = engine.PruneReleasedKeys(vk => vk == 0x49);
    Assert(pruned == 1, $"Expected 1 stuck key pruned, got {pruned}");
    Assert(engine.GetSnapshot().Direction == 5, "Direction should self-heal to 5");
    Assert(engine.GetSnapshot().ActiveButtons.Contains(ActionIds.S), "Physically held button I->S must remain active");

    // Duplicate binding conflict detection
    var cfg = engine.MutateConfig(c => c.Bindings[ActionIds.Dash] = c.Bindings[ActionIds.P]);
    var conflicts = AppConfig.FindConflictingActions(cfg.Bindings);
    Assert(conflicts.Contains(ActionIds.P) && conflicts.Contains(ActionIds.Dash) && conflicts.Count == 2,
        "Should detect exact conflicting actions P and Dash");
    return Task.CompletedTask;
});

// 5. Stick trail tracker (5 -> 2 -> 3 -> 6 + expiration pruning)
await RunTest("StickTrailTracker 236 polyline & expiration pruning", () =>
{
    var tracker = new StickTrailTracker();
    Assert(!tracker.HasSegments, "Tracker should start empty");
    Assert(tracker.RecordDirection(2, 1000), "5->2 should record");
    Assert(tracker.RecordDirection(3, 1040), "2->3 should record");
    Assert(tracker.RecordDirection(6, 1080), "3->6 should record");
    Assert(!tracker.RecordDirection(6, 1100), "Duplicate 6 should be ignored");

    var active = tracker.GetActiveSegments(1200, 320);
    Assert(active.Count == 3, $"Expected 3 segments (5->2, 2->3, 3->6), got {active.Count}");
    Assert(active[0].FromDir == 5 && active[0].ToDir == 2, "First segment should be 5->2");
    Assert(active[1].FromDir == 2 && active[1].ToDir == 3, "Second segment should be 2->3");
    Assert(active[2].FromDir == 3 && active[2].ToDir == 6, "Third segment should be 3->6");

    var pruned = tracker.GetActiveSegments(1350, 320);
    Assert(pruned.Count == 2, $"Expected 2 active segments after partial decay, got {pruned.Count}");

    var empty = tracker.GetActiveSegments(1500, 320);
    Assert(empty.Count == 0 && !tracker.HasSegments, "All segments should expire after duration");
    return Task.CompletedTask;
});

// 6. RawInput VK & physical Numpad scan-code normalization
await RunTest("RawInputListener VK & Numpad scan-code normalization", () =>
{
    Assert(RawInputListener.NormalizeVirtualKey(0xFF, 0, 0) == 0, "0xFF fake overrun key must be ignored");
    Assert(RawInputListener.NormalizeVirtualKey(0x11, 0x1D, 0) == 0xA2, "Left Ctrl should normalize to VK_LCONTROL");
    Assert(RawInputListener.NormalizeVirtualKey(0x11, 0x1D, 0x02) == 0xA3, "E0 Right Ctrl should normalize to VK_RCONTROL");
    Assert(RawInputListener.NormalizeVirtualKey(0x08, 0x0E, 0) == 0x08, "Backspace should stay 0x08");

    // Shift+Numpad4 / NumLock-off reports VKey=VK_LEFT (0x25) without E0, scanCode=0x4B -> must pin to VK_NUMPAD4 (0x64)
    Assert(RawInputListener.NormalizeVirtualKey(0x25, 0x4B, 0x00) == 0x64, "Physical Numpad 4 without E0 must normalize to VK_NUMPAD4 (0x64)");
    // Dedicated Left Arrow has scanCode=0x4B WITH E0 (0x02) -> must remain VK_LEFT (0x25)
    Assert(RawInputListener.NormalizeVirtualKey(0x25, 0x4B, 0x02) == 0x25, "Dedicated E0 Left Arrow must remain VK_LEFT (0x25)");
    return Task.CompletedTask;
});

// 7. ConfigStore atomic & debounced persistence round-trip
await RunTest("ConfigStore atomic & debounced persistence round-trip", () =>
{
    string tmpFile = Path.Combine(Path.GetTempPath(), $"wdidudo_test_{Guid.NewGuid():N}.json");
    try
    {
        using (var store = new ConfigStore(tmpFile))
        {
            var loadedDefaults = store.Load();
            Assert(loadedDefaults.SocdMode == SocdMode.Neutral, "Default SOCD must be Neutral");
            Assert(loadedDefaults.Bindings[ActionIds.Taunt] == 0x08, "Default Taunt must be Backspace");

            loadedDefaults.SocdMode = SocdMode.UpPriority;
            loadedDefaults.Appearance.PanelOpacity = 0.72;
            loadedDefaults.Appearance.WindowLeft = 640;
            loadedDefaults.Appearance.WindowTop = 360;
            store.ScheduleSave(loadedDefaults, debounceMs: 5000);
            // Disposing store must flush pending debounced save immediately
        }

        using var store2 = new ConfigStore(tmpFile);
        var reloaded = store2.Load();
        Assert(reloaded.SocdMode == SocdMode.UpPriority, "Debounced SOCD should flush on Dispose and reload");
        Assert(Math.Abs(reloaded.Appearance.PanelOpacity - 0.72) < 0.001, "Saved PanelOpacity should reload");
        Assert(reloaded.Appearance.WindowLeft == 640 && reloaded.Appearance.WindowTop == 360, "Saved WindowLeft/Top should reload");
    }
    finally
    {
        if (File.Exists(tmpFile)) File.Delete(tmpFile);
    }
    return Task.CompletedTask;
});

// 8. End-to-end Embedded Assets + WebSocket Push + CSWSH/CSRF Security + Drag Coordinate Preservation
await RunTest("LocalOverlayServer embedded assets, WebSocket push, Origin/CSRF defense & position preservation", async () =>
{
    string tmpFile = Path.Combine(Path.GetTempPath(), $"wdidudo_ws_test_{Guid.NewGuid():N}.json");
    int port = 17987;

    using var store = new ConfigStore(tmpFile);
    var cfg = store.Load();
    cfg.Port = port;
    using var engine = new InputStateEngine(cfg);

    // Pass webRootPath: null to verify embedded single-file resource serving!
    await using var server = new LocalOverlayServer(engine, store, port, webRootPath: null);
    await server.StartAsync();

    try
    {
        using var http = new HttpClient();
        string studioHtml = await http.GetStringAsync($"http://127.0.0.1:{port}/");
        Assert(studioHtml.Contains("WDidUDo"), "Embedded GET / should return Studio HTML");

        string overlayHtml = await http.GetStringAsync($"http://127.0.0.1:{port}/overlay");
        Assert(overlayHtml.Contains("ggst-renderer.js"), "Embedded GET /overlay should return OBS overlay HTML");

        string rendererJs = await http.GetStringAsync($"http://127.0.0.1:{port}/ggst-renderer.js");
        Assert(rendererJs.Contains("GgstControllerRenderer"), "Embedded GET /ggst-renderer.js should be served from memory");

        string apiCfgJson = await http.GetStringAsync($"http://127.0.0.1:{port}/api/config");
        Assert(apiCfgJson.Contains("\"socdMode\":\"Neutral\""), "GET /api/config should include Neutral SOCD");
        Assert(apiCfgJson.Contains("\"Taunt\":\"Backspace\""), "GET /api/config should include Backspace label for Taunt");

        // Security Check A: Cross-origin POST or GET with foreign Origin must be rejected (403)
        using (var evilReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/rebind/start"))
        {
            evilReq.Headers.Add("Origin", "https://evil.example");
            evilReq.Content = new StringContent("{\"actionId\":\"P\"}", Encoding.UTF8, "application/json");
            using var evilRes = await http.SendAsync(evilReq);
            Assert(evilRes.StatusCode == HttpStatusCode.Forbidden, $"Cross-origin POST must return 403, got {evilRes.StatusCode}");
            Assert(engine.GetCapturingAction() is null, "Cross-origin POST must not trigger rebind capture");
        }

        // Security Check B: Simple text/plain POST without X-WDidUDo-Client or application/json must be rejected (403)
        using (var csrfReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/rebind/start"))
        {
            csrfReq.Content = new StringContent("{\"actionId\":\"P\"}", Encoding.UTF8, "text/plain");
            using var csrfRes = await http.SendAsync(csrfReq);
            Assert(csrfRes.StatusCode == HttpStatusCode.Forbidden, $"Simple text/plain CSRF POST must return 403, got {csrfRes.StatusCode}");
        }

        // Drag position preservation check: simulate dragged overlay at (920, 540), then Web Studio POSTs config omitting WindowLeft/Top
        engine.MutateConfig(c =>
        {
            c.Appearance.WindowLeft = 920;
            c.Appearance.WindowTop = 540;
        });

        using (var validPost = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/config"))
        {
            validPost.Content = new StringContent(
                "{\"socdMode\":\"UpPriority\",\"appearance\":{\"panelOpacity\":0.6,\"scale\":1.0,\"trailDurationMs\":320,\"showStickTrail\":true,\"showDashOnBall\":true,\"clickThrough\":true,\"showDesktopOverlay\":true}}",
                Encoding.UTF8,
                "application/json");
            using var validRes = await http.SendAsync(validPost);
            Assert(validRes.IsSuccessStatusCode, "Valid JSON POST /api/config should succeed");
            var afterCfg = engine.GetConfig();
            Assert(afterCfg.SocdMode == SocdMode.UpPriority, "SOCD should update to UpPriority");
            Assert(afterCfg.Appearance.WindowLeft == 920 && afterCfg.Appearance.WindowTop == 540,
                "Web Studio config update must preserve dragged WindowLeft/WindowTop coordinates");
        }

        async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws)
        {
            var buf = new byte[8192];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var res = await ws.ReceiveAsync(buf, cts.Token);
            string text = Encoding.UTF8.GetString(buf, 0, res.Count);
            return JsonDocument.Parse(text);
        }

        // Role separation & real-time WebSocket push check
        using var wsOverlay = new ClientWebSocket();
        await wsOverlay.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?role=overlay"), CancellationToken.None);

        using var wsStudio = new ClientWebSocket();
        await wsStudio.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws?role=studio"), CancellationToken.None);

        using (var initDoc = await ReceiveJsonAsync(wsOverlay))
        {
            Assert(initDoc.RootElement.GetProperty("type").GetString() == "init", "First overlay WS frame must be init");
            Assert(initDoc.RootElement.GetProperty("state").GetProperty("direction").GetInt32() == 5, "Initial direction must be 5");
        }

        using (var studioInitDoc = await ReceiveJsonAsync(wsStudio))
        {
            Assert(studioInitDoc.RootElement.GetProperty("type").GetString() == "init", "First studio WS frame must be init");
        }

        Assert(server.ConnectedOverlayCount == 1 && server.ConnectedStudioCount == 1,
            $"Expected 1 overlay + 1 studio WS client, got overlay={server.ConnectedOverlayCount}, studio={server.ConnectedStudioCount}");

        engine.HandleRawKey(0x53, true); // S -> Down 2
        using (var dDoc = await ReceiveJsonAsync(wsOverlay))
        {
            Assert(dDoc.RootElement.GetProperty("type").GetString() == "input", "Expected input WS event");
            Assert(dDoc.RootElement.GetProperty("state").GetProperty("direction").GetInt32() == 2, "Expected direction 2");
        }

        engine.HandleRawKey(0x49, true); // I -> Slash S
        using (var bDoc = await ReceiveJsonAsync(wsOverlay))
        {
            var btns = bDoc.RootElement.GetProperty("state").GetProperty("activeButtons").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert(btns.Contains("S"), "Expected active button S on I press");
        }

        // UpPriority was set above: pressing Space while S held -> 8!
        engine.HandleRawKey(0x20, true);
        using (var uDoc = await ReceiveJsonAsync(wsOverlay))
        {
            Assert(uDoc.RootElement.GetProperty("state").GetProperty("direction").GetInt32() == 8, "Expected UpPriority 8 on S+Space");
        }

        await wsOverlay.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await wsStudio.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }
    finally
    {
        if (File.Exists(tmpFile)) File.Delete(tmpFile);
    }
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
