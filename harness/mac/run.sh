#!/bin/zsh
# run.sh <labs checkout> <slug> <results file>
# Builds Avalonia.Labs.Notifications from the checkout, packs the harness as a sealed .app and runs the macOS scenarios.
set -u
LABS=$1; SLUG=$2; OUT=$3
H=${0:A:h:h}; W=$(mktemp -d)
LSREG=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
DOTNET_ROOT=${DOTNET_ROOT:-$(dirname $(readlink -f $(which dotnet)))}
: > $OUT

fail() { echo "RESULT harness.build FAIL $1" >> $OUT; exit 0; }
dotnet build $LABS/src/Avalonia.Labs.Notifications -c Release -p:TargetFrameworks=net8.0 -v q -nologo || fail "Labs build failed"
# Single file, so Contents/MacOS holds only Mach-O files and the bundle can be sealed.
dotnet publish $H/Harness.csproj -c Release -r osx-$([[ $(uname -m) == arm64 ]] && echo arm64 || echo x64) --self-contained false -p:PublishSingleFile=true -p:DebugType=none \
  -p:LabsRoot=$LABS -v q -nologo -o $W/out || fail "harness build failed"
rm -f $W/out/*.pdb(N) $W/out/*.xml(N)
echo "publish output: $(ls $W/out | tr '\n' ' ')" >&2
clang -dynamiclib -fobjc-arc $H/mac/helper.m -o $W/out/libharness.dylib -framework Foundation -framework UserNotifications || fail "helper build failed"

# bundle <parent dir> <bundle id> <sealed|unsealed> -> prints the .app path
bundle() {
  local A=$1/Harness.app; rm -rf $A; mkdir -p $A/Contents; cp -R $W/out $A/Contents/MacOS
  cat > $A/Contents/Info.plist <<P
<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>Harness</string><key>CFBundleIdentifier</key><string>$2</string><key>CFBundleName</key><string>Harness</string><key>CFBundlePackageType</key><string>APPL</string><key>CFBundleShortVersionString</key><string>1.0</string></dict></plist>
P
  # stdout is the result, so codesign's output goes to stderr where the log shows it.
  codesign -s - --force $A/Contents/MacOS/*.dylib(N) >&2
  if [[ $3 == sealed ]]; then
    codesign -s - --force -i $2 $A >&2
    codesign --verify --deep --strict $A >&2 || echo "RESULT harness.sign_$2 FAIL bundle didn't verify after signing" >> $OUT
  else
    echo data > $A/Contents/MacOS/data.dll  # like a hand-made .NET bundle: only the SDK's own apphost signature
  fi
  $LSREG -f $A
  echo $A
}

# run <app> <scenario> [env assignments...] [-- extra args]
run() {
  local A=$1 S=$2; shift 2
  local envs=(--env DOTNET_ROOT=$DOTNET_ROOT) args=()
  while (( $# )); do if [[ $1 == -- ]]; then shift; args=("$@"); break; fi; envs+=(--env $1); shift; done
  local O=$(mktemp -d)
  echo "::group::$SLUG $S"
  perl -e 'alarm 120; exec @ARGV' open -W -n "${envs[@]}" --stdout $O/out --stderr $O/err $A --args $S "${args[@]}" \
    || echo "RESULT harness.$S FAIL timed out or failed to launch" >> $OUT
  cat $O/out; head -20 $O/err
  echo "::endgroup::"
  grep -a '^RESULT ' $O/out >> $OUT  # -a: a NUL in a log line makes grep call the file binary
}

mkdir -p ~/Applications
APP=$(bundle ~/Applications test.avalonia.harness.$SLUG sealed)
echo "::group::$SLUG diagnostics"
echo "user=$(id -un) session=$(launchctl managername) console=$(stat -f %Su /dev/console) arch=$(uname -m) os=$(sw_vers -productVersion)"
pgrep -lu $(id -u) usernoted || echo "no usernoted for this user"
pgrep -l usernoted || true
pgrep -l NotificationCenter || echo "NotificationCenter isn't running"
launchctl print-disabled gui/$(id -u) | grep -i notification || true
launchctl print gui/$(id -u)/com.apple.notificationcenterui.agent 2>&1 | grep -E 'state|pid|last exit' | head -5
codesign -dv $APP 2>&1 | grep -E 'Identifier|Sealed|Format' >&2
ls $APP/Contents/_CodeSignature 2>&1
$LSREG -dump 2>/dev/null | grep -E '^path:.*Harness.app|^identifier:.*harness' | head -5 || true
echo "lsregister dump lines: $($LSREG -dump 2>/dev/null | wc -l)"
echo "::endgroup::"
run $APP mac-main
echo "::group::$SLUG usernoted log after mac-main"
perl -e 'alarm 60; exec @ARGV' log show --last 1m --style compact --predicate 'process == "usernoted" OR subsystem == "com.apple.UserNotifications"' 2>/dev/null | grep -iv 'default.*heartbeat' | tail -40 || true
echo "::endgroup::"
run $APP mac-cfstring
run $APP mac-show-failures
run $APP mac-coac-1
run $APP mac-coac-2
run $APP mac-ids-1 -- --no-clear-on-close
run $APP mac-ids-2 -- --no-clear-on-close

# A bundle ID that has never asked for permission.
run $(bundle ~/Applications test.avalonia.harness.$SLUG.perm sealed) mac-permission

# Bundles macOS won't send notifications for.
HIDDEN=$(mktemp -d)/.hidden; mkdir -p $HIDDEN
run $(bundle $HIDDEN test.avalonia.harness.$SLUG.hidden sealed) mac-unavailable HARNESS_VARIANT=hidden_dir
run $(bundle ~/Applications test.avalonia.harness.$SLUG.unsealed unsealed) mac-unavailable HARNESS_VARIANT=unsealed_bundle
rm -rf ~/Applications/Harness.app
exit 0
