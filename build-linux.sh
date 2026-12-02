#!/usr/bin/env bash
# Builds dist/PrintMonitor-<version>-x64.msi on Linux, unsigned.
#
# Needs: .NET 8 SDK, wixl + msitools (Ubuntu: apt-get install dotnet-sdk-8.0 wixl msitools).
# WiX 5 (used by build.ps1) is Windows-only, so this uses wixl with installer/wixl/Package.wxs,
# a WiX v3-syntax port of installer/Package.wxs. Keep the two in step.
#
# After wixl, two fixes are applied with SQL because wixl drops them:
#   - ServiceInstall Vital flag (ErrorControl 0x8000)
#   - File version on PrintMonitor.exe
# Custom-action sequence numbers are set explicitly in the wixl .wxs, because wixl
# mis-resolves Before="StartServices"/"RemoveFiles" and schedules them outside the script.
#
# Usage: ./build-linux.sh [version]      (default 1.0.1)
set -euo pipefail

VERSION="${1:-1.0.1}"
[[ "$VERSION" =~ ^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}$ ]] || { echo "Version must be three numbers, e.g. 1.0.1" >&2; exit 1; }

ROOT="$(cd "$(dirname "$0")" && pwd)"
STAGE="$ROOT/build/stage"
DIST="$ROOT/dist"
MSI="$DIST/PrintMonitor-$VERSION-x64.msi"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

echo "==> Building PrintMonitor.exe $VERSION"
rm -rf "$STAGE"; mkdir -p "$STAGE" "$DIST"
dotnet build "$ROOT/service/PrintMonitor.csproj" -c Release -o "$STAGE" "-p:Version=$VERSION" --nologo
cp "$ROOT/README.md" "$STAGE/"
for f in PrintMonitor.exe PrintMonitor.exe.config PrintMonitor.default.ini README.md \
         wwwroot/index.html wwwroot/app.js wwwroot/app.css; do
  [[ -f "$STAGE/$f" ]] || { echo "Build output is missing $f" >&2; exit 1; }
done

echo "==> Building the MSI"
rm -f "$MSI"
wixl --arch x64 -D "ProductVersion=$VERSION" -D "StageDir=$STAGE" -o "$MSI" "$ROOT/installer/wixl/Package.wxs" \
  2> >(grep -v "no property named 'Platform'" >&2)
msibuild "$MSI" -q "UPDATE ServiceInstall SET ErrorControl = 32769 WHERE ServiceInstall = 'PrintMonitorService'"
msibuild "$MSI" -q "UPDATE File SET Version = '$VERSION.0', Language = '0' WHERE File = 'PrintMonitorExe'"

echo "==> Checking"
seq=$(msiinfo export "$MSI" InstallExecuteSequence | tr -d '\r')
num() { awk -F'\t' -v a="$1" '$1==a {print $3}' <<<"$seq"; }
(( $(num InstallInitialize) < $(num CleanupPrintMonitor) && $(num CleanupPrintMonitor) < $(num RemoveFiles) )) \
  || { echo "CleanupPrintMonitor is mis-sequenced" >&2; exit 1; }
(( $(num InstallServices) < $(num ConfigurePrintMonitor) && $(num ConfigurePrintMonitor) < $(num StartServices) )) \
  || { echo "ConfigurePrintMonitor is mis-sequenced" >&2; exit 1; }
msiinfo export "$MSI" Property | tr -d '\r' | grep -q "^ProductVersion	$VERSION$" || { echo "ProductVersion wrong" >&2; exit 1; }

echo
echo "Built $MSI"
echo "SHA256 $(sha256sum "$MSI" | cut -d' ' -f1)"
echo "Unsigned build. Sign on Windows (signtool) or use build.ps1 there for a signed release."
