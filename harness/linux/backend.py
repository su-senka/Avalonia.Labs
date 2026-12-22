#!/usr/bin/env python3
"""backend.py <state file>

Fake xdg-desktop-portal backend: owns org.freedesktop.impl.portal.Harness and implements
org.freedesktop.impl.portal.Notification. xdg-desktop-portal forwards the app's AddNotification /
RemoveNotification calls here. Every change is written to <state file> as JSON so the harness app
and run.sh can see what the portal was asked to show.

harness.Backend.Invoke(title, action, parameter) emits ActionInvoked for the newest notification with
that title, the way a notification server does when the user clicks it.
"""
import json, os, sys

import dbus, dbus.service, dbus.mainloop.glib
from gi.repository import GLib

NAME = "org.freedesktop.impl.portal.Harness"
PATH = "/org/freedesktop/portal/desktop"
IMPL = "org.freedesktop.impl.portal.Notification"
TEST = "harness.Backend"
VERSION = 2

state_file = sys.argv[1]
items = []  # [{"app_id", "id", "n"}] in the order they were added
log = []


def plain(v):
    if isinstance(v, dbus.types.UnixFd):
        return "<fd>"
    if isinstance(v, (dbus.ByteArray, bytes)):
        return f"<{len(v)} bytes>"
    if isinstance(v, dbus.Boolean):
        return bool(v)
    if isinstance(v, (str, int, float)):
        return v
    if isinstance(v, dict):
        return {str(k): plain(x) for k, x in v.items()}
    if isinstance(v, (list, tuple)):
        if getattr(v, "signature", None) == "y":
            return f"<{len(v)} bytes>"
        return [plain(x) for x in v]
    return repr(v)


def save():
    tmp = state_file + ".tmp"
    with open(tmp, "w") as f:
        json.dump({"notifications": items, "log": log[-200:]}, f, indent=1)
    os.replace(tmp, state_file)


def find(app_id, id):
    return next((i for i in items if i["app_id"] == app_id and i["id"] == id), None)


class Backend(dbus.service.Object):
    @dbus.service.method(IMPL, in_signature="ssa{sv}", out_signature="", byte_arrays=True)
    def AddNotification(self, app_id, id, n):
        n = plain(n)
        log.append(["add", str(app_id), str(id), n])
        print(f"AddNotification app_id={app_id!r} id={id!r} {json.dumps(n)}", flush=True)
        old = find(str(app_id), str(id))
        if old:
            old["n"] = n  # same app and id: the server updates the notification in place
        else:
            items.append({"app_id": str(app_id), "id": str(id), "n": n})
        save()

    @dbus.service.method(IMPL, in_signature="ss", out_signature="")
    def RemoveNotification(self, app_id, id):
        log.append(["remove", str(app_id), str(id)])
        print(f"RemoveNotification app_id={app_id!r} id={id!r}", flush=True)
        old = find(str(app_id), str(id))
        if old:
            items.remove(old)
        save()

    @dbus.service.signal(IMPL, signature="sssav")
    def ActionInvoked(self, app_id, id, action, parameter):
        pass

    @dbus.service.method(TEST, in_signature="ssav", out_signature="s")
    def Invoke(self, title, action, parameter):
        match = [i for i in items if i["n"].get("title") == title]
        if not match:
            return f"no notification titled {title!r}"
        i = match[-1]
        log.append(["invoke", i["app_id"], i["id"], str(action)])
        print(f"ActionInvoked app_id={i['app_id']!r} id={i['id']!r} action={action!r}", flush=True)
        self.ActionInvoked(i["app_id"], i["id"], action, dbus.Array(parameter, signature="v"))
        save()
        return f"invoked {action} on {i['app_id']}/{i['id']}"

    @dbus.service.method(dbus.PROPERTIES_IFACE, in_signature="ss", out_signature="v")
    def Get(self, iface, prop):
        return self.GetAll(iface)[prop]

    @dbus.service.method(dbus.PROPERTIES_IFACE, in_signature="s", out_signature="a{sv}")
    def GetAll(self, iface):
        if iface != IMPL:
            return {}
        return {"version": dbus.UInt32(VERSION), "SupportedOptions": dbus.Dictionary({}, signature="sv")}


dbus.mainloop.glib.DBusGMainLoop(set_as_default=True)
bus = dbus.SessionBus()
backend = Backend(bus, PATH)
save()
name = dbus.service.BusName(NAME, bus)
print(f"{NAME} ready", flush=True)
GLib.MainLoop().run()
