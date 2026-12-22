#!/bin/bash
# Build the PocketPad TV app without Gradle: aapt -> javac -> d8 -> zipalign -> apksigner.
# Needs a JDK and the Android SDK (ANDROID_HOME) with build-tools 35.0.0 and platform 35. Works in Git Bash too.
# Signed with the private PocketPad key (see docs/DEVELOPMENT.md), never with a file from the repo.
set -e
cd "$(dirname "$0")"
SDK="${ANDROID_HOME:?set ANDROID_HOME}"
command -v cygpath >/dev/null && SDK="$(cygpath -m "$SDK")" && BAT=.bat
BT="$SDK/build-tools/35.0.0"; AJ="$SDK/platforms/android-35/android.jar"
PROPS="${POCKETPAD_SIGNING:-$HOME/.local/secrets/android-signing/pocketpad.properties}"
[ -f "$PROPS" ] || { echo "signing key not found: $PROPS"; exit 1; }
prop() { sed -n "s/^$1=//p" "$PROPS" | tr -d '\r'; }
rm -rf build; mkdir -p build/classes build/dex build/gen

"$BT/aapt" package -f -m -J build/gen -M AndroidManifest.xml -S res -I "$AJ" -F build/base.apk
javac --release 8 -Xlint:-options -cp "$AJ" -d build/classes $(find java build/gen -name '*.java')
"$BT/d8$BAT" --release --min-api 24 --lib "$AJ" --output build/dex $(find build/classes -name '*.class')
( cd build/dex && "$BT/aapt" add ../base.apk classes.dex >/dev/null )
"$BT/zipalign" -f 4 build/base.apk build/aligned.apk
KEY_PASS="$(prop storePassword)" "$BT/apksigner$BAT" sign --ks "$(dirname "$PROPS")/$(prop storeFile)" \
  --ks-pass env:KEY_PASS --key-pass env:KEY_PASS --ks-key-alias "$(prop keyAlias)" --out build/PocketPad-TV.apk build/aligned.apk
ls -lh build/PocketPad-TV.apk
