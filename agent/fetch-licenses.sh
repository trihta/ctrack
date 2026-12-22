#!/usr/bin/env bash
# Puts the licences of the libraries inside the two agent programs into a folder: OpenCV, PDFium, Avalonia, SkiaSharp and
# HarfBuzz with what they contain, and zxing-cpp.
# Usage: agent/fetch-licenses.sh <folder>     Needs gh (with GH_TOKEN), curl and the restored NuGet
# packages (after dotnet publish of both programs). Each licence is the one of the version used. Fails if one isn't found.
set -euo pipefail
mkdir -p "$1"
DEST=$(cd "$1" && pwd)
HERE=$(cd "$(dirname "$0")" && pwd)
# pinned <url> <file name>: downloads an archive whose SHA-256 is under licenceArchives in bundle.json
pinned() { "$HERE/download.sh" "$1" "$(jq -r --arg n "$2" '.licenceArchives[$n]' "$HERE/bundle.json")" "$WORK/$2"; }
PACKAGES=$(cd "$(dirname "$0")/.." && pwd)/Directory.Packages.props
OPENCVSHARP=$(sed -n 's/.*Include="OpenCvSharp4" Version="\([^"]*\)".*/\1/p' "$PACKAGES")
OPENCV=$(echo "$OPENCVSHARP" | cut -d. -f1-3)

# licences <name> <owner/repo> <ref> <path pattern>: every licence file below the pattern
licences() {
  local paths p
  if [ -z "$3" ]; then echo "No version of $1 found"; exit 1; fi
  echo "$1: $2 $3"
  paths=$(gh api "repos/$2/git/trees/$3?recursive=1" --jq '.tree[] | select(.type == "blob") | .path' | grep -E "^$4([^/]*_)?(LICENSE|LICENCE|COPYING|COPYRIGHT)[^/]*$" || true)
  if [ -z "$paths" ]; then echo "No licence of $1 in $2 $3 at $4"; exit 1; fi
  for p in $paths; do
    gh api "repos/$2/contents/$p?ref=$3" -H "Accept: application/vnd.github.raw" > "$DEST/$1-$(echo "$p" | tr / -)"
  done
}
# The commit a NuGet package was built from.
commit() { sed -n 's/.*<repository [^>]*commit="\([0-9a-f]*\)".*/\1/p' ${NUGET_PACKAGES:-~/.nuget/packages}/"$1/$2/$1.nuspec"; }
licences opencvsharp shimat/opencvsharp "$(commit opencvsharp4 "$OPENCVSHARP")" ""
licences opencv opencv/opencv "$OPENCV" "(modules/(core|features2d)/(.*/)?)?"
# The libraries its slim build contains (Cv2.GetBuildInformation, "3rdparty dependencies").
for lib in include/opencl libjpeg-turbo libpng libtiff libwebp openexr openjpeg zlib; do
  licences opencv opencv/opencv "$OPENCV" "3rdparty/$lib/"
done
# ittnotify has its licence only at the top of its files.
gh api "repos/opencv/opencv/contents/3rdparty/ittnotify/include/ittnotify.h?ref=$OPENCV" -H "Accept: application/vnd.github.raw" \
  | awk '!done { print } /\*\// { done = 1 }' > "$DEST/opencv-3rdparty-ittnotify-LICENSE.txt"
grep -qi license "$DEST/opencv-3rdparty-ittnotify-LICENSE.txt" || { echo "No licence of ittnotify"; exit 1; }
cat >> "$DEST/opencv-3rdparty-ittnotify-LICENSE.txt" <<'BSD'

BSD-3-Clause:
Redistribution and use in source and binary forms, with or without modification, are permitted provided that the
following conditions are met:
1. Redistributions of source code must retain the above copyright notice, this list of conditions and the following
   disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice, this list of conditions and the following
   disclaimer in the documentation and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors may be used to endorse or promote products
   derived from this software without specific prior written permission.
THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES,
INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL,
SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
BSD
# The fonts of the desktop app.
FONTS=$(cd "$(dirname "$0")/.." && pwd)/src/Ctrack.ReceiptAgent.Desktop/Assets/Fonts
for font in Inter SpaceGrotesk; do cp "$FONTS/$font-LICENSE.txt" "$DEST/font-$font-LICENSE.txt"; done
# The desktop app's window: Avalonia draws with Skia and HarfBuzz, on Windows through ANGLE.
ASSETS=$(cd "$(dirname "$0")/.." && pwd)/src/Ctrack.ReceiptAgent.Desktop/obj/project.assets.json
version() {
  local v; v=$(jq -r --arg n "$1/" '.libraries | keys[] | select(startswith($n)) | ltrimstr($n)' "$ASSETS")
  if [ -z "$v" ]; then echo "The desktop app doesn't use $1 (or wasn't published yet)" >&2; exit 1; fi
  echo "$v"
}
# packaged <package> <file>...: licence files that are in the NuGet package itself
packaged() {
  local v f; v=$(version "$1")
  for f in "${@:2}"; do cp ${NUGET_PACKAGES:-~/.nuget/packages}/"${1,,}/$v/$f" "$DEST/${1,,}-$f"; done
}
AVALONIA=$(version Avalonia)
for f in licence.md NOTICE.md; do
  gh api "repos/AvaloniaUI/Avalonia/contents/$f?ref=$AVALONIA" -H "Accept: application/vnd.github.raw" > "$DEST/avalonia-$f"
done
# The same files in the packages for each system.
packaged SkiaSharp LICENSE.txt THIRD-PARTY-NOTICES.txt
packaged HarfBuzzSharp.NativeAssets.Linux LICENSE.txt THIRD-PARTY-NOTICES.txt
packaged Avalonia.Angle.Windows.Natives LICENSE
licences tmds-dbus tmds/Tmds.DBus "$(commit tmds.dbus.protocol "$(version Tmds.DBus.Protocol)")" ""
gh api repos/kekekeks/MicroCom/license -H "Accept: application/vnd.github.raw" > "$DEST/microcom-LICENSE.txt"

ZXING=$(commit zxingcpp "$(sed -n 's/.*Include="ZXingCpp" Version="\([^"]*\)".*/\1/p' "$PACKAGES")")
licences zxing-cpp zxing-cpp/zxing-cpp "$ZXING" "(core/(.*/)?)?"
# Its barcode writer, a submodule.
licences zint zint/zint "$(gh api "repos/zxing-cpp/zxing-cpp/contents/zint?ref=$ZXING" --jq .sha)" ""

# PDFium: the release its NuGet package was made from holds its licence and those of everything in it.
PDFIUM=$(sed -n 's/.*Include="bblanchon.PDFium.Linux" Version="[0-9]*\.[0-9]*\.\([0-9]*\)".*/\1/p' "$PACKAGES")
WORK=$(mktemp -d)
pinned "https://github.com/bblanchon/pdfium-binaries/releases/download/chromium%2F$PDFIUM/pdfium-linux-x64.tgz" pdfium-linux-x64.tgz
tar xzf "$WORK/pdfium-linux-x64.tgz" -C "$WORK" --wildcards '*LICENSE*' '*licenses/*' || { echo "No licences of PDFium $PDFIUM:"; tar tzf "$WORK/pdfium-linux-x64.tgz"; exit 1; }
(cd "$WORK" && find . -type f ! -name '*.tgz' | while read -r p; do cp "$p" "$DEST/pdfium-$(basename "$p")"; done)
[ -s "$DEST/pdfium-LICENSE" ] && [ -s "$DEST/pdfium-freetype.txt" ] || { echo "PDFium's licences are not where they were"; ls "$WORK"; exit 1; }

# Intel IPP comes to OpenCV as an archive that holds its licence.
CMAKE=$(gh api "repos/opencv/opencv/contents/3rdparty/ippicv/ippicv.cmake?ref=$OPENCV" -H "Accept: application/vnd.github.raw")
COMMIT=$(echo "$CMAKE" | sed -n 's/.*IPPICV_COMMIT "\([0-9a-f]*\)".*/\1/p' | head -1)
ARCHIVE=$(echo "$CMAKE" | grep -oE 'ippicv_[A-Za-z0-9_.]*lnx_intel64[A-Za-z0-9_.]*\.tgz' | head -1)
WORK=$(mktemp -d)
echo "$CMAKE" | grep -iE 'lnx_intel64|HASH'; curl -fsSL "https://raw.githubusercontent.com/opencv/opencv_3rdparty/$COMMIT/ippicv/$ARCHIVE" | md5sum
pinned "https://raw.githubusercontent.com/opencv/opencv_3rdparty/$COMMIT/ippicv/$ARCHIVE" "$ARCHIVE"
FOUND=$(tar tzf "$WORK/$ARCHIVE" | grep -iE '/[^/]*(license|licence|eula|third-party)[^/]*\.(txt|rtf|md)$' || true)
if [ -z "$FOUND" ]; then echo "No licence in $ARCHIVE:"; tar tzf "$WORK/$ARCHIVE" | head -40; exit 1; fi
for p in $FOUND; do tar xzOf "$WORK/$ARCHIVE" "$p" > "$DEST/intel-ipp-$(basename "$p")"; done
ls -l "$DEST"
