#!/usr/bin/env bash
# Builds dist/PrintMonitor-<version>-x64.msi on Linux, unsigned.
#
# Needs: .NET 8 SDK, wixl + msitools (Ubuntu: apt-get install dotnet-sdk-8.0 wixl msitools).
# The installer is defined in installer/Package.wxs (WiX v3 syntax, as wixl reads).
#
# After wixl, two fixes are applied with SQL because wixl drops them:
#   - ServiceInstall Vital flag (ErrorControl 0x8000)
#   - File version on PrintMonitor.exe
# Custom-action sequence numbers are set explicitly in installer/Package.wxs, because wixl
# mis-resolves Before="StartServices"/"RemoveFiles" and schedules them outside the script.
#
# The automated tests in tests/ run first; the MSI is only built if they all pass.
#
# Usage: ./build-linux.sh [version]      (default: the VERSION file)
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
VERSION="${1:-$(tr -d '[:space:]' < "$ROOT/VERSION")}"
[[ "$VERSION" =~ ^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}$ ]] || { echo "Version must be three numbers, e.g. 1.2.3" >&2; exit 1; }
STAGE="$ROOT/build/stage"
DIST="$ROOT/dist"
MSI="$DIST/PrintMonitor-$VERSION-x64.msi"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

echo "==> Running tests"
dotnet run --project "$ROOT/tests/PrintMonitor.Tests.csproj" -c Release --nologo \
  || { echo "Tests failed; no MSI was built" >&2; exit 1; }

echo "==> Building PrintMonitor.exe $VERSION"
rm -rf "$STAGE"; mkdir -p "$STAGE" "$DIST"
dotnet build "$ROOT/service/PrintMonitor.csproj" -c Release -o "$STAGE" "-p:Version=$VERSION" --nologo
cp "$ROOT/README.md" "$STAGE/"
for f in PrintMonitor.exe PrintMonitor.exe.config PrintMonitor.default.ini PrintMonitor.ico README.md \
         wwwroot/index.html wwwroot/app.js wwwroot/app.css; do
  [[ -f "$STAGE/$f" ]] || { echo "Build output is missing $f" >&2; exit 1; }
done

echo "==> Building the MSI"
rm -f "$MSI"
wixl --arch x64 -D "ProductVersion=$VERSION" -D "StageDir=$STAGE" -o "$MSI" "$ROOT/installer/Package.wxs" \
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
# The two SQL patches above fail silently if wixl ever renames the rows; make sure they landed.
msiinfo export "$MSI" ServiceInstall | tr -d '\r' | awk -F'\t' '$1=="PrintMonitorService" && $6==32769 {ok=1} END {exit !ok}' \
  || { echo "ServiceInstall ErrorControl patch did not apply" >&2; exit 1; }
msiinfo export "$MSI" File | tr -d '\r' | awk -F'\t' -v v="$VERSION.0" '$1=="PrintMonitorExe" && $5==v {ok=1} END {exit !ok}' \
  || { echo "PrintMonitor.exe file-version patch did not apply" >&2; exit 1; }

echo
echo "Built $MSI"
echo "SHA256 $(sha256sum "$MSI" | cut -d' ' -f1)"
echo "Unsigned build."
