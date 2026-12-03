#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
BUILD_DIR="${ROOT_DIR}/build"
APPDIR="${BUILD_DIR}/AppDir"
DIST_DIR="${ROOT_DIR}/dist"
OUT_APPIMAGE="${DIST_DIR}/ChestTracker-x86_64.AppImage"

echo "==> Cleaning previous AppDir"
rm -rf "${APPDIR}"
mkdir -p \
  "${APPDIR}/usr/bin" \
  "${APPDIR}/usr/lib" \
  "${APPDIR}/usr/share/applications" \
  "${APPDIR}/usr/share/icons/hicolor/scalable/apps" \
  "${APPDIR}/usr/share/icons/hicolor/256x256/apps" \
  "${DIST_DIR}"

echo "==> 1/4 Publishing self-contained linux-x64 .NET backend"
dotnet publish "${ROOT_DIR}/backend/ChestTrackerBackend.csproj" \
  -c Release \
  -r linux-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:PublishTrimmed=false \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:AllowMissingPrunePackageData=true \
  -o "${BUILD_DIR}/backend-publish"

cp "${BUILD_DIR}/backend-publish/chesttracker-backend" "${APPDIR}/usr/bin/chesttracker-backend"
chmod +x "${APPDIR}/usr/bin/chesttracker-backend"
cp -r "${BUILD_DIR}/backend-publish/wwwroot" "${APPDIR}/usr/bin/wwwroot"

echo "==> 2/4 Building native Linux GTK3 + WebKitGTK + LayerShell/X11 shell"
cmake -S "${ROOT_DIR}/shell" -B "${BUILD_DIR}/shell-build" -DCMAKE_BUILD_TYPE=Release
cmake --build "${BUILD_DIR}/shell-build" -j"$(nproc)"
cp "${BUILD_DIR}/shell-build/chesttracker-shell" "${APPDIR}/usr/bin/chesttracker-shell"
chmod +x "${APPDIR}/usr/bin/chesttracker-shell"

echo "==> 3/4 Assembling AppDir metadata & icons"
cp "${SCRIPT_DIR}/AppRun" "${APPDIR}/AppRun"
chmod +x "${APPDIR}/AppRun"

cp "${SCRIPT_DIR}/chesttracker.desktop" "${APPDIR}/chesttracker.desktop"
cp "${SCRIPT_DIR}/chesttracker.desktop" "${APPDIR}/usr/share/applications/chesttracker.desktop"

cp "${SCRIPT_DIR}/chesttracker.svg" "${APPDIR}/chesttracker.svg"
cp "${SCRIPT_DIR}/chesttracker.svg" "${APPDIR}/usr/share/icons/hicolor/scalable/apps/chesttracker.svg"
cp "${SCRIPT_DIR}/chesttracker.svg" "${APPDIR}/usr/share/icons/hicolor/256x256/apps/chesttracker.svg"
ln -sf "chesttracker.svg" "${APPDIR}/.DirIcon"

# Bundle libgtk-layer-shell if present on the build host so it works out of the box on Wayland
if LAYER_LIB="$(ldconfig -p | awk '/libgtk-layer-shell\.so\.0/{print $NF; exit}')" && [[ -n "${LAYER_LIB}" && -f "${LAYER_LIB}" ]]; then
  cp -L "${LAYER_LIB}" "${APPDIR}/usr/lib/"
fi

echo "==> 4/4 Packaging x86_64 AppImage with appimagetool"
APPIMAGETOOL="$(command -v appimagetool || true)"
if [[ -z "${APPIMAGETOOL}" ]]; then
  APPIMAGETOOL="${BUILD_DIR}/appimagetool-x86_64.AppImage"
  if [[ ! -x "${APPIMAGETOOL}" ]]; then
    echo "Downloading appimagetool-x86_64.AppImage..."
    curl -fsSL -o "${APPIMAGETOOL}" \
      "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
    chmod +x "${APPIMAGETOOL}"
  fi
fi

ARCH=x86_64 "${APPIMAGETOOL}" "${APPDIR}" "${OUT_APPIMAGE}"
chmod +x "${OUT_APPIMAGE}"

echo ""
echo "Done! Built: ${OUT_APPIMAGE}"
