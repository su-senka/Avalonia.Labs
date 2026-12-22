#!/bin/bash
# run.sh <labs checkout> <slug> <results file>
# Builds Avalonia.Labs.Notifications from the checkout and runs the Linux scenarios against the real
# xdg-desktop-portal frontend on a private session bus. The portal's notification backend is
# backend.py, which records what the portal was asked to show. The app runs under Xvfb.
set -u
LABS=$1; SLUG=$2; OUT=$3
H=$(cd "$(dirname "$0")/.." && pwd); W=$(mktemp -d)
: > "$OUT"

fail() { echo "RESULT harness.build FAIL $1" >> "$OUT"; exit 0; }
dotnet build "$LABS/src/Avalonia.Labs.Notifications" -c Release -p:TargetFrameworks=net8.0 -v q -nologo || fail "Labs build failed"
dotnet publish "$H/Harness.csproj" -c Release -r linux-x64 --self-contained false -p:LabsRoot="$LABS" -v q -nologo -o "$W/out" || fail "harness build failed"

PORTAL=$(ls /usr/libexec/xdg-desktop-portal /usr/lib/xdg-desktop-portal 2>/dev/null | head -1)
[ -n "$PORTAL" ] || fail "xdg-desktop-portal isn't installed"

export XDG_RUNTIME_DIR=$W/run XDG_CONFIG_HOME=$W/config XDG_DATA_HOME=$W/data XDG_CURRENT_DESKTOP=harness
export XDG_DESKTOP_PORTAL_DIR=$W/portals HARNESS_STATE=$W/state.json
mkdir -p -m 700 "$XDG_RUNTIME_DIR"; mkdir -p "$XDG_DESKTOP_PORTAL_DIR" "$XDG_CONFIG_HOME/xdg-desktop-portal" "$XDG_DATA_HOME"
cat > "$XDG_DESKTOP_PORTAL_DIR/harness.portal" <<EOF
[portal]
DBusName=org.freedesktop.impl.portal.Harness
Interfaces=org.freedesktop.impl.portal.Notification
UseIn=harness
EOF
# Older portals read portals.conf from XDG_CONFIG_HOME, newer ones also from XDG_DESKTOP_PORTAL_DIR.
printf '[preferred]\ndefault=harness\n' | tee "$XDG_CONFIG_HOME/xdg-desktop-portal/harness-portals.conf" > "$XDG_DESKTOP_PORTAL_DIR/harness-portals.conf"

# bus <name> <with service dirs: yes|no>: starts a dbus-daemon and exports its address.
bus() {
  { echo '<busconfig><type>session</type><listen>unix:tmpdir=/tmp</listen>'
    [ "$2" = yes ] && echo '<standard_session_servicedirs/>'
    echo '<policy context="default"><allow send_destination="*" eavesdrop="true"/><allow eavesdrop="true"/><allow own="*"/></policy></busconfig>'
  } > "$W/$1.conf"
  dbus-daemon --config-file="$W/$1.conf" --fork --print-address=3 --print-pid=4 3>"$W/$1.addr" 4>"$W/$1.pid"
  export DBUS_SESSION_BUS_ADDRESS=$(cat "$W/$1.addr")
}

wait_name() {
  for _ in $(seq 50); do
    gdbus call --session --dest org.freedesktop.DBus --object-path /org/freedesktop/DBus \
      --method org.freedesktop.DBus.NameHasOwner "$1" 2>/dev/null | grep -q true && return 0
    sleep 0.2
  done
  return 1
}

# run <scenario> [args...]
run() {
  local S=$1; shift
  echo "::group::$SLUG $S"
  timeout 120 dotnet "$W/out/Harness.dll" "$S" "$@" > "$W/$S.out" 2>&1; local code=$?
  cat "$W/$S.out"
  echo "::endgroup::"
  grep -a '^RESULT ' "$W/$S.out" >> "$OUT"
  [ $code = 0 ] || echo "RESULT harness.$S FAIL exit code $code" >> "$OUT"
}

# count <title prefix>: notifications the backend still shows.
count() { python3 -c 'import json,sys; print(sum(1 for i in json.load(open(sys.argv[1]))["notifications"] if i["n"].get("title","").startswith(sys.argv[2])))' "$HARNESS_STATE" "$1"; }

Xvfb :99 -screen 0 1280x800x24 -nolisten tcp > "$W/xvfb.log" 2>&1 &
export DISPLAY=:99

bus main yes
python3 "$H/linux/backend.py" "$HARNESS_STATE" > "$W/backend.log" 2>&1 &
wait_name org.freedesktop.impl.portal.Harness || fail "backend didn't start: $(cat $W/backend.log)"
"$PORTAL" -v -r > "$W/portal.log" 2>&1 &
wait_name org.freedesktop.portal.Desktop || fail "xdg-desktop-portal didn't start: $(tail -5 $W/portal.log)"

echo "::group::$SLUG diagnostics"
. /etc/os-release; echo "os=$PRETTY_NAME portal=$PORTAL $($PORTAL --version 2>&1 | head -1)"
dpkg-query -W xdg-desktop-portal 2>/dev/null || true
gdbus call --session --dest org.freedesktop.portal.Desktop --object-path /org/freedesktop/portal/desktop \
  --method org.freedesktop.DBus.Properties.Get org.freedesktop.portal.Notification version \
  || echo "RESULT harness.portal FAIL the portal doesn't expose org.freedesktop.portal.Notification" >> "$OUT"
echo "::endgroup::"

run linux-main
run linux-coac-1
sleep 2
left=$(count "Harness linux-coac-1")
if grep -aq '^RESULT linux.coac_1_shown PASS' "$W/linux-coac-1.out"; then
  echo "RESULT linux.clear_on_app_close $([ "$left" = 0 ] && echo PASS || echo FAIL) $left of 2 still shown after the app exited with ClearOnAppClose=true" >> "$OUT"
else
  echo "RESULT linux.clear_on_app_close SKIP the first run didn't show its notifications" >> "$OUT"
fi
run linux-ids-1 --no-clear-on-close
run linux-ids-2

# Another unsandboxed client with a notification of its own, kept connected while linux-foreign runs.
python3 -c '
import dbus, time
bus = dbus.SessionBus()
n = dbus.Interface(bus.get_object("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop"), "org.freedesktop.portal.Notification")
n.AddNotification("77", {"title": dbus.String("Other app"), "default-action": dbus.String("default")})
print("other client showed 77", flush=True)
time.sleep(60)' > "$W/other.log" 2>&1 &
OTHER=$!
sleep 1; cat "$W/other.log"
run linux-foreign
kill $OTHER 2>/dev/null

run linux-appid --app-id=test.avalonia.harness
mkdir -p "$XDG_DATA_HOME/applications"
printf '[Desktop Entry]\nType=Application\nName=Harness\nExec=true\n' > "$XDG_DATA_HOME/applications/test.avalonia.harness.desktop"
run linux-appid-desktop --app-id=test.avalonia.harness

echo "::group::$SLUG portal and backend logs"
tail -60 "$W/portal.log"; cat "$W/backend.log"
echo "::endgroup::"
kill "$(cat $W/main.pid)" 2>/dev/null

# A session bus without a portal (desktops without xdg-desktop-portal), then no session bus at all.
bus noportal no
run linux-no-portal
kill "$(cat $W/noportal.pid)" 2>/dev/null
unset DBUS_SESSION_BUS_ADDRESS
run linux-no-bus
exit 0
