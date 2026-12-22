// CI checks for Avalonia.Labs.Notifications. Each run of the app is one scenario; it prints
//   RESULT <check> PASS|FAIL|SKIP <detail>
// lines that run.sh / run.ps1 collect. Some checks span two runs (state left in Notification Center / Action Center).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Labs.Notifications;
using Avalonia.Logging;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

static class Program
{
    public static string Scenario = "";
    public static bool ClearOnAppClose = true;
    // Linux: whether CreateNotification worked in OnFrameworkInitializationCompleted, and exceptions that reached the dispatcher.
    public static bool? StartupCreate;
    public static readonly ConcurrentQueue<string> Unhandled = new();

    [STAThread]
    public static int Main(string[] args)
    {
        Scenario = args.FirstOrDefault() ?? "";
        ClearOnAppClose = !args.Contains("--no-clear-on-close");
        Logger.Sink = Sink.Instance;
#if !WINDOWS
        // Before Labs asks for permission for the first time.
        if (OperatingSystem.IsMacOS()) Mac.h_ci_provisional();
#endif
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithAppNotifications(new AppNotificationOptions
            {
                ClearOnAppClose = ClearOnAppClose,
                AppId = args.FirstOrDefault(a => a.StartsWith("--app-id="))?.Substring("--app-id=".Length)
            })
            .StartWithClassicDesktopLifetime(args);
    }

    public static void Log(string s) { Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}"); Console.Out.Flush(); }

    public static void Result(string check, bool? pass, string detail)
    {
        Console.WriteLine($"RESULT {check} {(pass is null ? "SKIP" : pass.Value ? "PASS" : "FAIL")} {detail}");
        Console.Out.Flush();
    }
}

class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var lifetime = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        lifetime.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        lifetime.MainWindow = new Window { Title = "Harness " + Program.Scenario, Width = 320, Height = 100 };
        if (OperatingSystem.IsLinux())
        {
            // An exception thrown from Labs' async void Show/Close lands here; in an app without a handler it's a crash.
            // Record it and keep going so the other checks still run.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Program.Log("UNHANDLED " + e.Exception);
                Program.Unhandled.Enqueue(e.Exception.GetType().Name + ": " + e.Exception.Message);
                e.Handled = true;
            };
            // What an app does in OnFrameworkInitializationCompleted, right after WithAppNotifications' AfterSetup.
            if (Program.Scenario == "linux-main") Program.StartupCreate = NativeNotificationManager.Current?.CreateNotification(null) is not null;
        }
        base.OnFrameworkInitializationCompleted();
        Dispatcher.UIThread.Post(async () =>
        {
            try { await Checks.Run(Program.Scenario); }
            catch (Exception e) { Program.Log("CRASH " + e); Program.Result("harness." + Program.Scenario, false, e.GetType().Name + ": " + e.Message); }
            lifetime.Shutdown();
        });
    }
}

static class Checks
{
    static readonly List<NativeNotificationCompletedEventArgs> Completed = new();
    static readonly ConcurrentDictionary<NativeNotificationCompletedEventArgs, bool> OnUiThread = new();

    public static async Task Run(string scenario)
    {
        var mgr = NativeNotificationManager.Current;
        Program.Log($"scenario={scenario} manager={mgr?.GetType().Name ?? "null"} clearOnAppClose={Program.ClearOnAppClose}");
        if (mgr is not null)
            mgr.NotificationCompleted += (_, e) =>
            {
                Program.Log($"NotificationCompleted id={e.NotificationId} activated={e.IsActivated} cancelled={e.IsCancelled} action={e.ActionTag ?? "null"}");
                lock (Completed) Completed.Add(e);
                OnUiThread[e] = Dispatcher.UIThread.CheckAccess();
            };

        switch (scenario)
        {
#if !WINDOWS
            case "mac-main": await MacMain(mgr!); break;
            case "mac-permission": await MacPermission(mgr!); break;
            case "mac-coac-1": await ShowAndWait(mgr!, 2, Mac.Count); break;
            case "mac-coac-2": MacCoac2(); break;
            case "mac-ids-1": await ShowAndWait(mgr!, 1, Mac.Count); break;
            case "mac-ids-2": await MacIds2(mgr!); break;
            case "mac-unavailable": await MacUnavailable(mgr); break;
            case "mac-cfstring": MacCfString(); break;
            case "mac-show-failures": await MacShowFailures(mgr!); break;
            case "linux-main": await LinuxMain(mgr!); break;
            case "linux-coac-1":
            case "linux-ids-1": await LinuxShowAndExit(mgr!, scenario == "linux-ids-1" ? 1 : 2); break;
            case "linux-ids-2": await LinuxIds2(mgr!); break;
            case "linux-foreign": await LinuxForeign(mgr!); break;
            case "linux-appid":
            case "linux-appid-desktop": await LinuxAppId(mgr!); break;
            case "linux-no-portal":
            case "linux-no-bus": await LinuxUnavailable(mgr, scenario.Replace("linux-", "linux.").Replace('-', '_')); break;
#else
            case "win-main": await WinMain(mgr!); break;
            case "win-ids-1": await ShowAndWait(mgr!, 1, () => Win.History(mgr!).Length); break;
            case "win-ids-2": await WinIds2(mgr!); break;
#endif
            default: Program.Log("unknown scenario"); break;
        }
    }

    static INativeNotification Show(INativeNotificationManager mgr, string tag, TimeSpan? expiration = null)
    {
        var n = mgr.CreateNotification(null) ?? throw new InvalidOperationException("CreateNotification returned null");
        n.Title = "Harness " + tag;
        n.Message = Program.Scenario;
        n.Tag = tag;
        n.Expiration = expiration;
        n.Show();
        Program.Log($"Show() id={n.Id} tag={tag}");
        return n;
    }

    public static Task<bool> UntilPublic(Func<bool> condition, int timeoutMs) => Until(condition, timeoutMs);

    static async Task<bool> Until(Func<bool> condition, int timeoutMs)
    {
        for (var waited = 0; waited <= timeoutMs; waited += 250)
        {
            if (condition()) return true;
            await Task.Delay(250);
        }
        return condition();
    }

    static async Task ShowAndWait(INativeNotificationManager mgr, int count, Func<int> current)
    {
        var before = current();
        for (var i = 1; i <= count; i++) Show(mgr, Program.Scenario + "-" + i);
        var ok = await Until(() => current() >= before + count, 10_000);
        Program.Log($"shown {count}, now {current()} (ok={ok})");
    }

    static NativeNotificationCompletedEventArgs? CompletedFor(uint id)
    {
        lock (Completed) return Completed.LastOrDefault(e => e.NotificationId == id);
    }

#if !WINDOWS
    static async Task MacMain(INativeNotificationManager mgr)
    {
        Mac.h_wipe();
        await Task.Delay(1000);

        var one = Show(mgr, "one");
        var two = Show(mgr, "two");
        var shown = await Until(() => Mac.Count() == 2, 10_000);
        Program.Result("mac.show_delivers", shown, $"delivered={Mac.Ids()} auth={Mac.h_auth_status()}");
        if (!shown) return;

        one.Close();
        var closed = await Until(() => Mac.Count() == 1, 5_000);
        Program.Result("mac.close_removes_delivered", closed, $"after Close(): delivered={Mac.Ids()}");
        Program.Result("mac.close_updates_active", mgr.ActiveNotifications.Count == 1, $"ActiveNotifications={mgr.ActiveNotifications.Count} after closing 1 of 2");

        mgr.CloseAll();
        var all = await Until(() => Mac.Count() == 0, 5_000);
        Program.Result("mac.closeall_removes_delivered", all, $"after CloseAll(): delivered={Mac.Ids()}");
        Mac.h_wipe();
        await Until(() => Mac.Count() == 0, 5_000);

        Show(mgr, "expire", TimeSpan.FromSeconds(3));
        var appeared = await Until(() => Mac.Count() == 1, 5_000);
        await Task.Delay(5000);
        Program.Result("mac.expiration_removes", appeared && await Until(() => Mac.Count() == 0, 3_000), $"Expiration=3s, 8s later delivered={Mac.Ids()}");
        Mac.h_wipe();
        await Until(() => Mac.Count() == 0, 5_000);

        var options = Mac.h_category_options("default");
        Program.Result("mac.dismiss_category", options >= 0 && (options & 1) != 0, $"default category options={options} (-1 = not registered, needs CustomDismissAction = 1)");

        var activated = Show(mgr, "activate");
        await Until(() => Mac.Count() == 1, 5_000);
        var sent = await Task.Run(() => Mac.h_send_response(Mac.Ids(), "com.apple.UNNotificationDefaultActionIdentifier"));
        if (sent == -1) Program.Result("mac.activate_reported", null, "UNNotificationResponse factory not available");
        else
        {
            await Until(() => CompletedFor(activated.Id) is not null, 3_000);
            var e = CompletedFor(activated.Id);
            Program.Result("mac.activate_reported", e is { IsActivated: true, IsCancelled: false }, $"sent={sent} event={(e is null ? "none" : $"activated={e.IsActivated} cancelled={e.IsCancelled} action={e.ActionTag}")}");
        }
        Mac.h_wipe();
        await Until(() => Mac.Count() == 0, 5_000);

        var dismissed = Show(mgr, "dismiss");
        await Until(() => Mac.Count() == 1, 5_000);
        sent = await Task.Run(() => Mac.h_send_response(Mac.Ids(), "com.apple.UNNotificationDismissActionIdentifier"));
        if (sent == -1) Program.Result("mac.dismiss_reported", null, "UNNotificationResponse factory not available");
        else
        {
            await Until(() => CompletedFor(dismissed.Id) is not null, 3_000);
            var e = CompletedFor(dismissed.Id);
            Program.Result("mac.dismiss_reported", e is { IsCancelled: true, IsActivated: false, ActionTag: null }, $"sent={sent} event={(e is null ? "none" : $"activated={e.IsActivated} cancelled={e.IsCancelled} action={e.ActionTag}")}");
        }
        Mac.h_wipe();
    }

    // Fresh bundle ID: two Show() calls before permission is decided.
    static async Task MacPermission(INativeNotificationManager mgr)
    {
        Program.Log($"auth at start={Mac.h_auth_status()}");
        Show(mgr, "first");
        Show(mgr, "second");
        var both = await Until(() => Mac.Count() == 2, 10_000);
        var warnings = Sink.Messages.Where(m => m.Contains("authorization failed")).ToArray();
        Program.Result("mac.show_before_permission_answered", both, $"delivered={Mac.Ids()} auth={Mac.h_auth_status()} authWarnings={warnings.Length}");
        Mac.h_wipe();
    }

    static async Task MacShowFailures(INativeNotificationManager mgr)
    {
        Mac.h_wipe();
        // Show() is still waiting for the authorization callback here.
        var early = Show(mgr, "closed-early");
        early.Close();
        await Task.Delay(4_000);
        Program.Result("mac.close_while_waiting_for_permission", Mac.Count() == 0,
            $"Close() right after Show(), 4s later delivered=[{Mac.Ids()}] active=[{string.Join(",", mgr.ActiveNotifications.Keys)}]");

        Mac.h_fail_add();
        var failed = Show(mgr, "add-fails");
        var logged = await Until(() => Sink.Messages.Any(m => m.Contains("Unable to show notification")), 4_000);
        var active = mgr.ActiveNotifications.ContainsKey(failed.Id);
        Program.Result("mac.add_failure_forgets", !active && logged, $"addNotificationRequest failed: still active={active} warningLogged={logged}");
        Mac.h_wipe();
    }

    static void MacCoac2()
    {
        var left = Mac.Ids();
        Program.Result("mac.clear_on_app_close", Mac.Count() == 0, $"previous run showed 2 with ClearOnAppClose=true and exited; left now: [{left}]");
        Mac.h_wipe();
    }

    static async Task MacIds2(INativeNotificationManager mgr)
    {
        var before = Mac.Ids();
        Show(mgr, "second-run");
        var two = await Until(() => Mac.Count() == 2, 5_000);
        Program.Result("mac.ids_unique_across_runs", two, $"left from the previous run: [{before}], after showing one more: [{Mac.Ids()}]");
        Mac.h_wipe();
    }

    // Run from a bundle macOS won't send notifications for. Labs should say so instead of failing every Show().
    // The detail also records whether delivery really fails there, which is what the check assumes.
    static async Task MacUnavailable(INativeNotificationManager? mgr)
    {
        var variant = Environment.GetEnvironmentVariable("HARNESS_VARIANT") ?? "?";
        var warned = Sink.Messages.Where(m => m.StartsWith("[Warning")).ToArray();
        string delivery;
        if (mgr is null)
        {
            delivery = "not tried";
        }
        else
        {
            Show(mgr, "unavailable");
            var delivered = await Until(() => Mac.Count() > 0, 8_000);
            delivery = $"delivered={delivered} auth={Mac.h_auth_status()} authWarnings={Sink.Messages.Count(m => m.Contains("authorization failed"))}";
            Mac.h_wipe();
        }
        Program.Result($"mac.unavailable_{variant}", mgr is null, $"manager={(mgr is null ? "null" : mgr.GetType().Name)} startupWarnings={warned.Length} {delivery}");
    }

    static void MacCfString()
    {
        var getString = typeof(NativeNotificationManager).Assembly.GetType("AppleInterop.CFString")!
            .GetMethod("GetString", BindingFlags.Public | BindingFlags.Static, [typeof(IntPtr)])!;
        var bad = new List<string>();
        foreach (var text in new[] { "The operation couldn’t be completed. (UNErrorDomain error 1.)", "Привіт, як справи?", "ok 👍", "plain ascii" })
        {
            var cf = Mac.CFStringCreateWithCharacters(IntPtr.Zero, text, text.Length);
            var back = (string?)getString.Invoke(null, [cf]);
            Mac.CFRelease(cf);
            if (back != text) bad.Add($"'{text}' -> '{back?.Replace("\0", "\\0")}'");
        }
        Program.Result("mac.cfstring_non_ascii", bad.Count == 0, bad.Count == 0 ? "4 strings round-trip" : string.Join("; ", bad));
    }
    static async Task LinuxMain(INativeNotificationManager mgr)
    {
        Program.Result("linux.create_at_startup", Program.StartupCreate == true, $"CreateNotification in OnFrameworkInitializationCompleted returned {(Program.StartupCreate == true ? "a notification" : "null")}");
        var available = await Linux.WaitAvailable(mgr);
        Program.Result("linux.available", available, "manager reports the portal as available within 10s");
        if (!available) return;

        var one = Show(mgr, "one");
        var two = Show(mgr, "two");
        var shown = await Until(() => Linux.Count() == 2, 5_000);
        Program.Result("linux.show_delivers", shown, $"backend shows [{Linux.Describe()}]");
        if (!shown) return;

        Program.Log(await Linux.Invoke("Harness one", "default"));
        await Until(() => CompletedFor(one.Id) is not null, 5_000);
        var e = CompletedFor(one.Id);
        Program.Result("linux.activate_reported", e is { IsActivated: true, NotificationTag: "one" }, e is null ? "no NotificationCompleted" : $"activated={e.IsActivated} tag={e.NotificationTag} action={e.ActionTag}");
        Program.Result("linux.completed_on_ui_thread", e is not null && OnUiThread.TryGetValue(e, out var ui) && ui, e is null ? "no event" : $"raised on the UI thread: {OnUiThread.GetValueOrDefault(e)}");

        var btn = mgr.CreateNotification(null)!;
        btn.Title = "Harness btn"; btn.Tag = "btn";
        btn.SetActions([new NativeNotificationAction("Do it", "act1")]);
        btn.Show();
        await Until(() => Linux.Find("Harness btn") is not null, 5_000);
        Program.Log(await Linux.Invoke("Harness btn", "act1"));
        await Until(() => CompletedFor(btn.Id) is not null, 5_000);
        e = CompletedFor(btn.Id);
        Program.Result("linux.failed_show_forgotten", Linux.Find("Harness btn") is not null || !mgr.ActiveNotifications.ContainsKey(btn.Id),
            $"portal has btn: {Linux.Find("Harness btn") is not null}, ActiveNotifications=[{string.Join(",", mgr.ActiveNotifications.Keys)}]");
        Program.Result("linux.action_reported", e is { IsActivated: false, ActionTag: "act1", NotificationTag: "btn" }, $"buttons sent: {Linux.Find("Harness btn")?["n"]?["buttons"]?.ToJsonString()}; event: {(e is null ? "none" : $"action={e.ActionTag} tag={e.NotificationTag}")}");

        var reply = mgr.CreateNotification(null)!;
        reply.Title = "Harness reply"; reply.Tag = "reply"; reply.ReplyActionTag = "reply";
        reply.Show();
        await Until(() => Linux.Find("Harness reply") is not null, 5_000);
        var sent = Linux.Find("Harness reply")?["n"];
        Program.Result("linux.reply_button_sent", sent?.ToJsonString().Contains("im.reply-with-text") == true, $"ReplyActionTag set, portal got {sent?.ToJsonString()}");

        two.Close();
        var closed = await Until(() => Linux.Find("Harness two") is null, 5_000);
        Program.Result("linux.close_removes", closed, $"after Close(): [{Linux.Describe()}]");
        Program.Result("linux.close_updates_active", !mgr.ActiveNotifications.ContainsKey(two.Id), $"ActiveNotifications=[{string.Join(",", mgr.ActiveNotifications.Keys)}]");

        mgr.CloseAll();
        var all = await Until(() => Linux.Count() == 0, 5_000);
        Program.Result("linux.closeall_removes", all && mgr.ActiveNotifications.Count == 0, $"after CloseAll(): backend [{Linux.Describe()}], ActiveNotifications={mgr.ActiveNotifications.Count}");

        Show(mgr, "expire", TimeSpan.FromSeconds(3));
        var appeared = await Until(() => Linux.Count() == 1, 5_000);
        await Task.Delay(5000);
        Program.Result("linux.expiration_removes", appeared && await Until(() => Linux.Count() == 0, 3_000), $"Expiration=3s, 8s later backend [{Linux.Describe()}]");
        mgr.CloseAll();
        await Until(() => Linux.Count() == 0, 5_000);

        // Last: on the bug this throws on the UI thread.
        var before = Program.Unhandled.Count;
        var upd = Show(mgr, "update");
        await Until(() => Linux.Find("Harness update") is not null, 5_000);
        upd.Title = "Harness update v2";
        upd.Show();
        var updated = await Until(() => Linux.Find("Harness update v2") is not null, 5_000);
        Program.Result("linux.show_twice_updates", updated && Linux.Count() == 1 && Program.Unhandled.Count == before,
            $"second Show() with a new title: backend [{Linux.Describe()}], exceptions: [{string.Join("; ", Program.Unhandled.Skip(before))}]");
        Program.Result("linux.no_unhandled_exceptions", Program.Unhandled.IsEmpty, $"[{string.Join("; ", Program.Unhandled)}]");
        mgr.CloseAll();
        await Until(() => Linux.Count() == 0, 5_000);
    }

    // First run of a two-run check: show, make sure the portal got it, exit.
    static async Task LinuxShowAndExit(INativeNotificationManager mgr, int count)
    {
        var check = Program.Scenario.Replace("linux-", "linux.").Replace('-', '_') + "_shown";
        if (!await Linux.WaitAvailable(mgr)) { Program.Result(check, false, "portal not available"); return; }
        var before = Linux.Count();
        await ShowAndWait(mgr, count, Linux.Count);
        Program.Result(check, Linux.Count() == before + count, $"backend shows [{Linux.Describe()}]");
    }

    // run.sh keeps another client connected that showed "Other app" with id 77. Clicking it must not reach us.
    static async Task LinuxForeign(INativeNotificationManager mgr)
    {
        if (!await Linux.WaitAvailable(mgr)) { Program.Result("linux.ignores_foreign_ids", null, "portal not available"); return; }
        var mine = Show(mgr, "mine");
        await Until(() => Linux.Find("Harness mine") is not null, 5_000);
        Program.Log(await Linux.Invoke("Other app", "default"));
        await Task.Delay(3000);
        List<NativeNotificationCompletedEventArgs> got;
        lock (Completed) got = Completed.ToList();
        Program.Result("linux.ignores_foreign_ids", got.Count == 0,
            $"backend [{Linux.Describe()}]; NotificationCompleted after clicking the other client's notification: [{string.Join(", ", got.Select(e => $"id={e.NotificationId} tag={e.NotificationTag ?? "null"} activated={e.IsActivated}"))}]");
        mgr.CloseAll();
        _ = mine;
    }

    // Informational: which app id the portal uses with AppNotificationOptions.AppId set, with and without a .desktop file.
    static async Task LinuxAppId(INativeNotificationManager mgr)
    {
        var check = Program.Scenario.Replace("linux-", "linux.").Replace('-', '_');
        if (!await Linux.WaitAvailable(mgr)) { Program.Result(check, false, "portal not available"); return; }
        Show(mgr, Program.Scenario);
        var shown = await Until(() => Linux.Find("Harness " + Program.Scenario) is not null, 5_000);
        var n = Linux.Find("Harness " + Program.Scenario);
        Program.Result(check, shown, $"AppId=test.avalonia.harness, portal app id: '{n?["app_id"]}', log: [{string.Join(" | ", Sink.Messages.Where(m => m.Contains("register", StringComparison.OrdinalIgnoreCase)))}]");
        mgr.CloseAll();
        await Until(() => Linux.Find("Harness " + Program.Scenario) is null, 5_000);
    }

    static async Task LinuxIds2(INativeNotificationManager mgr)
    {
        if (!await Linux.WaitAvailable(mgr)) { Program.Result("linux.ids_unique_across_runs", null, "portal not available"); return; }
        var before = Linux.Describe();
        var count = Linux.Count();
        Show(mgr, "second-run");
        var both = await Until(() => Linux.Count() == count + 1, 5_000);
        Program.Result("linux.ids_unique_across_runs", both, $"left from the previous run: [{before}], after showing one more: [{Linux.Describe()}]");
        mgr.CloseAll();
    }

    static async Task LinuxUnavailable(INativeNotificationManager? mgr, string check)
    {
        await Task.Delay(3000);
        INativeNotification? n = null;
        string? error = null;
        try { n = mgr?.CreateNotification(null); n?.Show(); }
        catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
        await Task.Delay(2000);
        Program.Result(check, error is null && Program.Unhandled.IsEmpty,
            $"app started; manager={mgr?.GetType().Name ?? "null"} CreateNotification={(n is null ? "null" : "a notification")} error={error ?? "none"} unhandled=[{string.Join("; ", Program.Unhandled)}]");
    }
#else
    static async Task WinMain(INativeNotificationManager mgr)
    {
        mgr.CloseAll();
        await Until(() => Win.History(mgr).Length == 0, 5_000);

        var one = Show(mgr, "one");
        var two = Show(mgr, "two");
        var shown = await Until(() => Win.History(mgr).Length == 2, 10_000);
        Program.Result("win.show_in_history", shown, $"history=[{string.Join(",", Win.History(mgr))}] aumid={Win.Aumid(mgr)}");

        // Nobody watches the runner's screen, so the popup times out right away and raises Dismissed(TimedOut).
        // Labs logs every Dismissed it gets; UserCanceled itself needs a person.
        var wired = await Until(() => Sink.Messages.Any(m => m.Contains("dismissed", StringComparison.OrdinalIgnoreCase) && m.Contains($"| {one.Id} |")), 5_000);
        Program.Result("win.dismiss_event_wired", wired, wired ? "Dismissed reached Labs" : "no Dismissed seen by Labs within 5s");

        one.Close();
        var closed = await Until(() => Win.History(mgr).Length == 1, 5_000);
        Program.Result("win.close_removes", closed, $"after Close(): history=[{string.Join(",", Win.History(mgr))}]");

        mgr.CloseAll();
        var all = await Until(() => Win.History(mgr).Length == 0, 5_000);
        Program.Result("win.closeall_removes", all, $"after CloseAll(): history=[{string.Join(",", Win.History(mgr))}]");

        Show(mgr, "expire", TimeSpan.FromSeconds(3));
        var appeared = await Until(() => Win.History(mgr).Length == 1, 5_000);
        await Task.Delay(6000);
        Program.Result("win.expiration_removes", appeared && await Until(() => Win.History(mgr).Length == 0, 3_000), $"Expiration=3s, 9s later history=[{string.Join(",", Win.History(mgr))}]");
        mgr.CloseAll();
        _ = two;
    }

    static async Task WinIds2(INativeNotificationManager mgr)
    {
        var before = string.Join(",", Win.History(mgr));
        Show(mgr, "second-run");
        var two = await Until(() => Win.History(mgr).Length == 2, 5_000);
        Program.Result("win.ids_unique_across_runs", two, $"left from the previous run: [{before}], after showing one more: [{string.Join(",", Win.History(mgr))}]");
        mgr.CloseAll();
    }
#endif
}

// Talks to backend.py: its state file says what the portal was asked to show, Invoke clicks a notification.
static class Linux
{
    static JsonArray Items()
    {
        try { return JsonNode.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("HARNESS_STATE")!))!["notifications"]!.AsArray(); }
        catch { return new JsonArray(); }
    }

    public static int Count() => Items().Count;
    public static JsonNode? Find(string title) => Items().LastOrDefault(i => (string?)i?["n"]?["title"] == title);
    public static string Describe() => string.Join(", ", Items().Select(i => $"{i?["app_id"]}/{i?["id"]}:{i?["n"]?["title"]}"));

    // The manager's own flag, so waiting doesn't call CreateNotification (each call takes an id).
    public static Task<bool> WaitAvailable(INativeNotificationManager mgr)
    {
        var field = mgr.GetType().GetField("_isAvailable", BindingFlags.NonPublic | BindingFlags.Instance);
        // A bool on upstream main, a TaskCompletionSource<bool> with fix/linux-create-at-startup.
        return Checks.UntilPublic(() => field?.GetValue(mgr) switch
        {
            null => mgr.CreateNotification(null) is not null,
            bool b => b,
            TaskCompletionSource<bool> t => t.Task is { IsCompleted: true, Result: true },
            var other => throw new InvalidOperationException($"unexpected _isAvailable type {other.GetType()}")
        }, 10_000);
    }

    public static Task<string> Invoke(string title, string action) => Task.Run(() =>
    {
        var psi = new ProcessStartInfo("gdbus") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "call", "--session", "--dest", "org.freedesktop.impl.portal.Harness", "--object-path", "/org/freedesktop/portal/desktop",
                     "--method", "harness.Backend.Invoke", title, action, "@av []" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(5000);
        return "backend: " + output.Trim();
    });
}

#if !WINDOWS
static class Mac
{
    const string L = "libharness.dylib";
    [DllImport(L)] public static extern void h_ci_provisional();
    [DllImport(L)] public static extern int h_auth_status();
    [DllImport(L)] public static extern int h_delivered_count();
    [DllImport(L)] static extern void h_delivered_ids(byte[] buf, int len);
    [DllImport(L)] public static extern void h_wipe();
    [DllImport(L)] public static extern void h_fail_add();
    [DllImport(L)] public static extern long h_category_options([MarshalAs(UnmanagedType.LPUTF8Str)] string id);
    [DllImport(L)] public static extern int h_send_response([MarshalAs(UnmanagedType.LPUTF8Str)] string id, [MarshalAs(UnmanagedType.LPUTF8Str)] string action);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", CharSet = CharSet.Unicode)]
    public static extern IntPtr CFStringCreateWithCharacters(IntPtr alloc, string chars, nint length);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    public static extern void CFRelease(IntPtr cf);

    public static int Count() => h_delivered_count();

    public static string Ids()
    {
        var buf = new byte[4096];
        h_delivered_ids(buf, buf.Length);
        return System.Text.Encoding.UTF8.GetString(buf, 0, Array.IndexOf(buf, (byte)0));
    }
}
#else
static class Win
{
    public static string Aumid(INativeNotificationManager mgr)
    {
        var field = mgr.GetType().GetField("_aumid", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var value = field.GetValue(mgr)!;
        return (string)value.GetType().GetField("Item1")!.GetValue(value)!;
    }

    public static string[] History(INativeNotificationManager mgr) =>
        Windows.UI.Notifications.ToastNotificationManager.History.GetHistory(Aumid(mgr)).Select(t => t.Tag).ToArray();
}
#endif

class Sink : ILogSink
{
    public static readonly Sink Instance = new();
    public static readonly ConcurrentQueue<string> Store = new();
    public static IEnumerable<string> Messages => Store;

    public bool IsEnabled(LogEventLevel level, string area) => area is "Notifications" or LogArea.Platform || level >= LogEventLevel.Warning;
    public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Add(level, area, messageTemplate, []);
    public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] values) => Add(level, area, messageTemplate, values);

    static void Add(LogEventLevel level, string area, string template, object?[] values)
    {
        var line = $"[{level} {area}] {template} | {string.Join(" | ", values)} |".Replace("\0", "\\0");
        Store.Enqueue(line);
        if (level >= LogEventLevel.Information || template.Contains("dismissed", StringComparison.OrdinalIgnoreCase)) Program.Log(line);
    }
}
