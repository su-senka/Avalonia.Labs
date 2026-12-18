// Exploratory checks of what toast notifications do on a CI runner, where nobody can click.
using System;
using System.Linq;
using System.Threading;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

const string Aumid = "Avalonia.Labs.Harness.Spike";
void L(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");

L($"os={Environment.OSVersion} interactive={Environment.UserInteractive} session={System.Diagnostics.Process.GetCurrentProcess().SessionId}");

// Same registration the Labs code does for unpackaged apps.
using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{Aumid}"))
    key.SetValue("DisplayName", "Harness spike");

var notifier = ToastNotificationManager.CreateToastNotifier(Aumid);
try { L($"notifier.Setting={notifier.Setting}"); } catch (Exception e) { L($"notifier.Setting threw {e.HResult:X8} {e.Message}"); }
var history = ToastNotificationManager.History;
string Hist() { try { return string.Join(",", history.GetHistory(Aumid).Select(t => t.Tag)); } catch (Exception e) { return $"threw {e.HResult:X8}"; } }

ToastNotification Make(string tag, TimeSpan? expire = null)
{
    var xml = new XmlDocument();
    xml.LoadXml($"<toast launch='x'><visual><binding template='ToastGeneric'><text>Spike {tag}</text><text>body</text></binding></visual></toast>");
    var t = new ToastNotification(xml) { Tag = tag, Group = "spike" };
    if (expire is { } e) t.ExpirationTime = DateTimeOffset.Now + e;
    t.Dismissed += (_, ev) => L($"event Dismissed tag={tag} reason={ev.Reason}");
    t.Activated += (_, _) => L($"event Activated tag={tag}");
    t.Failed += (_, ev) => L($"event Failed tag={tag} error={ev.ErrorCode?.HResult:X8}");
    return t;
}

var a = Make("a"); notifier.Show(a); L("shown a");
Thread.Sleep(2000); L($"history after show a: [{Hist()}]");
notifier.Hide(a); L("Hide(a)"); Thread.Sleep(2000); L($"history after Hide(a): [{Hist()}]");

var b = Make("b"); notifier.Show(b); L("shown b"); Thread.Sleep(2000);
history.Remove("b", "spike", Aumid); L("history.Remove(b)"); Thread.Sleep(2000); L($"history after Remove(b): [{Hist()}]");

var c = Make("c", TimeSpan.FromSeconds(4)); notifier.Show(c); L("shown c with ExpirationTime +4s");
var d = Make("d"); notifier.Show(d); L("shown d, waiting 20s for popup timeouts");
Thread.Sleep(20000); L($"history after 20s: [{Hist()}]");

// Same tag and group again: does it replace d?
var d2 = Make("d"); notifier.Show(d2); L("shown d again"); Thread.Sleep(2000); L($"history after second d: [{Hist()}]");
history.Clear(Aumid); Thread.Sleep(1000); L($"history after Clear: [{Hist()}]");
L("done");
