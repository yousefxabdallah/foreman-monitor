#!/usr/bin/env bash
# Builds dist/PrintMonitor-<version>-x64.msi on Linux and signs PrintMonitor.exe and the MSI.
#
# Needs: .NET 8 SDK, wixl + msitools, osslsigncode
#   (Ubuntu: apt-get install dotnet-sdk-8.0 wixl msitools osslsigncode).
#
# Signing: SIGN_PFX=<path to .pfx> SIGN_PASSWORD_FILE=<file holding its password> ./build-linux.sh 1.0.4
# The .pfx must hold the certificate in signing/YousefAbdallah-CodeSigning.cer. Never commit the .pfx.
# Without SIGN_PFX the build is unsigned. No timestamp is added (the timestamp servers are not
# reachable from the build machine), so signatures are valid until the certificate expires in 2036.
# The installer is defined in installer/Package.wxs (WiX v3 syntax, as wixl reads).
#
# After wixl, two fixes are applied with SQL because wixl drops them:
#   - ServiceInstall Vital flag (ErrorControl 0x8000)
#   - File version on PrintMonitor.exe
# Custom-action sequence numbers are set explicitly in installer/Package.wxs, because wixl
# mis-resolves Before="StartServices"/"RemoveFiles" and schedules them outside the script.
#
# Usage: ./build-linux.sh [version]      (default 1.0.4)
set -euo pipefail

VERSION="${1:-1.0.4}"
[[ "$VERSION" =~ ^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}$ ]] || { echo "Version must be three numbers, e.g. 1.0.4" >&2; exit 1; }

ROOT="$(cd "$(dirname "$0")" && pwd)"
STAGE="$ROOT/build/stage"
DIST="$ROOT/dist"
MSI="$DIST/PrintMonitor-$VERSION-x64.msi"
CERT="$ROOT/signing/YousefAbdallah-CodeSigning.cer"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

sign() {  # sign <file> <description>
  osslsigncode sign -pkcs12 "$SIGN_PFX" -readpass "$SIGN_PASSWORD_FILE" -h sha256 -n "$2" \
    -in "$1" -out "$1.signed" >/dev/null
  mv "$1.signed" "$1"
  osslsigncode verify -CAfile "$CERT_PEM" -in "$1" >/dev/null || { echo "Signature check failed on $1" >&2; exit 1; }
}

if [[ -n "${SIGN_PFX:-}" ]]; then
  [[ -f "$SIGN_PFX" && -f "${SIGN_PASSWORD_FILE:-}" ]] || { echo "SIGN_PFX and SIGN_PASSWORD_FILE must both be files" >&2; exit 1; }
  CERT_PEM="$(mktemp)"; trap 'rm -f "$CERT_PEM"' EXIT
  openssl x509 -inform DER -in "$CERT" -out "$CERT_PEM"
  pfx_fp=$(openssl pkcs12 -in "$SIGN_PFX" -passin "file:$SIGN_PASSWORD_FILE" -nokeys -clcerts 2>/dev/null \
           | openssl x509 -noout -fingerprint -sha256)
  [[ "$pfx_fp" == "$(openssl x509 -in "$CERT_PEM" -noout -fingerprint -sha256)" ]] \
    || { echo "SIGN_PFX does not match $CERT" >&2; exit 1; }
fi

echo "==> Building PrintMonitor.exe $VERSION"
rm -rf "$STAGE"; mkdir -p "$STAGE" "$DIST"
dotnet build "$ROOT/service/PrintMonitor.csproj" -c Release -o "$STAGE" "-p:Version=$VERSION" --nologo
cp "$ROOT/README.md" "$STAGE/"
for f in PrintMonitor.exe PrintMonitor.exe.config PrintMonitor.default.ini README.md \
         wwwroot/index.html wwwroot/app.js wwwroot/app.css; do
  [[ -f "$STAGE/$f" ]] || { echo "Build output is missing $f" >&2; exit 1; }
done
[[ -n "${SIGN_PFX:-}" ]] && { echo "==> Signing PrintMonitor.exe"; sign "$STAGE/PrintMonitor.exe" "Print Monitor service"; }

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

# Signing changes the file, so it comes after every MSI edit.
[[ -n "${SIGN_PFX:-}" ]] && { echo "==> Signing the MSI"; sign "$MSI" "Print Monitor $VERSION"; }

echo
echo "Built $MSI"
echo "SHA256 $(sha256sum "$MSI" | cut -d' ' -f1)"
if [[ -n "${SIGN_PFX:-}" ]]; then echo "Signed by $(openssl x509 -in "$CERT_PEM" -noout -subject | sed 's/.*CN *= *//')"; else echo "Unsigned build."; fi
