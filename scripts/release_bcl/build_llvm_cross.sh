#!/bin/bash
# LLVM-enabled libnx-arm64 mono-aot-cross, run inside monobuild-llvm.
# /build/runtime-llvm is a dedicated checkout; /work is this repository (read-only).
# Generate target offsets first, then build the linux-x64 host compiler with LLVM.
set -euo pipefail
cd /build/runtime-llvm
# Apply the compiler-only fix even for manual rebuilds. Refuse an unknown source
# shape instead of producing another compiler that silently falls back on hot methods.
AOT_PATCH=${TERRABUILDER_MONO_AOT_PATCH:-/work/native/patches/mono-aot-large-method-ssa.patch}
if [ ! -f "$AOT_PATCH" ]; then
  echo "Missing $AOT_PATCH; mount terrabuilder-nx at /work or set TERRABUILDER_MONO_AOT_PATCH" >&2
  exit 1
fi
if ! git apply --reverse --check "$AOT_PATCH" 2>/dev/null; then
  git apply "$AOT_PATCH"
fi
export ICU_NX_INSTALL_DIR=/mono-nx/icu/libnx
export NUGET_PACKAGES=${NUGET_PACKAGES:-/build/nuget-packages}
if [ -n "${TERRABUILDER_CA_BUNDLE:-}" ]; then
  export SSL_CERT_FILE=$TERRABUILDER_CA_BUNDLE
  export CURL_CA_BUNDLE=$SSL_CERT_FILE REQUESTS_CA_BUNDLE=$SSL_CERT_FILE NODE_EXTRA_CA_CERTS=$SSL_CERT_FILE
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1
if [ "${SKIP_STEP1:-0}" != 1 ]; then
  echo "== step 1: offsets header (Switch toolchain)"
  ROOTFS_DIR=/opt/devkitpro ./build.sh -s mono.aotcross /p:MonoGenerateOffsetsOSGroups=libnx
fi
echo "== step 2: linux-x64 cross compiler with LLVM (host toolchain)"
# LLVM 19's bundled libc++ headers need clang >= 19 (clang-14 fails in mini-llvm-cpp.cpp);
# image localhost/monobuild-llvm:local adds Debian bookworm's clang-19.
unset ROOTFS_DIR
./build.sh -s mono /p:AotHostArchitecture=x64 /p:AotHostOS=linux /p:MonoCrossAOTTargetOS=libnx \
  /p:SkipMonoCrossJitConfigure=true /p:BuildMonoAOTCrossCompilerOnly=true /p:MonoAOTEnableLLVM=true \
  /p:Compiler=clang-19
echo "== result"
find artifacts/bin/mono -name mono-aot-cross -path '*libnx*' -exec ls -la {} \;
find artifacts -maxdepth 6 -type f \( -name llc -o -name opt \) | head
