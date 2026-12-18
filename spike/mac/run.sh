#!/bin/zsh
# Builds the spike app as differently packaged bundles and runs each case.
set -u
H=${0:A:h}; W=$(mktemp -d)
clang -fobjc-arc -fmodules $H/spike.m -o $W/spike -framework AppKit -framework UserNotifications -framework Security || exit 1
LSREG=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister

# bundle <dir> <id> <sealed|unsealed>
bundle() {
  local A=$1/Spike.app; rm -rf $A; mkdir -p $A/Contents/MacOS; cp $W/spike $A/Contents/MacOS/Spike
  cat > $A/Contents/Info.plist <<P
<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>Spike</string><key>CFBundleIdentifier</key><string>$2</string><key>CFBundleName</key><string>Spike</string><key>CFBundlePackageType</key><string>APPL</string><key>CFBundleShortVersionString</key><string>1.0</string></dict></plist>
P
  if [[ $3 == sealed ]]; then codesign -s - --force -i $2 $A 2>/dev/null
  else echo data > $A/Contents/MacOS/data.dll; codesign -s - --force $A/Contents/MacOS/Spike 2>/dev/null; fi  # like a hand-made .NET bundle
  $LSREG -f $A; echo $A
}
# run <app> <case>
run() { local O=$(mktemp -d); perl -e 'alarm 40; exec @ARGV' open -W -n --stdout $O/out --stderr $O/err $1 --args $2 || echo "[$2] (timed out or failed to launch)"; cat $O/out; head -3 $O/err; }

mkdir -p ~/Applications
run $(bundle ~/Applications test.spike.provisional sealed) provisional
run $(bundle ~/Applications test.spike.twoalert sealed) two-alert
run $(bundle ~/Applications test.spike.twoprov sealed) two-provisional
run $(bundle ~/Applications test.spike.unsealed unsealed) unsealed
H2=$(mktemp -d)/.hidden; mkdir -p $H2
run $(bundle $H2 test.spike.hidden sealed) hidden
exit 0
