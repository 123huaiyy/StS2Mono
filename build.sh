#!/usr/bin/env bash
# Builds StS2Mono.dylib (Mono runtime + AOT-compiled CoreLib + bridge + SwiftUI Steam Workshop/Mod Manager)
# for iOS arm64 and collects the matching base class library. Needs macOS with Xcode.
# No game files are involved.
#
# Inputs (environment):
#   MONO_BUILD   output of `mono/build-mono.sh ios`: Mono built from Microsoft's
#                sources with StS2Mono's interpreter patches, and the AOT compiler
#                from the same build
#   HARMONY_OUT  output of `harmony/build.sh`: 0Harmony.dll rewritten for StS2Mono
#                and StS2Mono.Harmony.dll
# The class libraries, CoreLib and their native helpers come from Microsoft's
# runtime package of the same version.
set -euo pipefail

NET_VERSION="${NET_VERSION:-9.0.22}"
BRIDGE_VERSION="${BRIDGE_VERSION:-dev}"
MIN_IOS="16.0"

ROOT="$(cd "$(dirname "$0")" && pwd)"
WORK="$ROOT/work/bridge"
OUT="$ROOT/out"
MONO_BUILD="$(cd "${MONO_BUILD:?set MONO_BUILD to the output of mono/build-mono.sh ios}" && pwd)"
HARMONY_OUT="$(cd "${HARMONY_OUT:?set HARMONY_OUT to the output of harmony/build.sh}" && pwd)"
rm -rf "$WORK" "$OUT"
mkdir -p "$WORK" "$OUT/dotnet"

SDK="$(xcrun --sdk iphoneos --show-sdk-path)"
CC="$(xcrun --sdk iphoneos -f clang)"
SWIFTC="$(xcrun --sdk iphoneos -f swiftc)"
CFLAGS=(-isysroot "$SDK" -arch arm64 -miphoneos-version-min="$MIN_IOS")

fetch() {
    local id="$1" dest="$2"
    echo "::group::download $id $NET_VERSION"
    curl -fsSL --retry 5 -o "$WORK/$id.nupkg" \
        "https://api.nuget.org/v3-flatcontainer/$id/$NET_VERSION/$id.$NET_VERSION.nupkg"
    mkdir -p "$dest"
    unzip -q -o "$WORK/$id.nupkg" -d "$dest"
    echo "::endgroup::"
}

fetch microsoft.netcore.app.runtime.mono.ios-arm64 "$WORK/runtime"
NATIVE="$WORK/runtime/runtimes/ios-arm64/native"
LIB="$WORK/runtime/runtimes/ios-arm64/lib/net9.0"
MONO_LIB="$MONO_BUILD/lib"
AOT="$MONO_BUILD/cross/mono-aot-cross"
chmod +x "$MONO_BUILD/cross/"* # build artifacts lose the executable bit

# The interpreter cannot create native<->managed trampolines without a JIT, so
# CoreLib is AOT-compiled with interpreter support, the way .NET for iOS does it.
# We also AOT-compile hot BCL assemblies that mods never Harmony-patch (LINQ,
# collections, JSON, Regex, Memory, Numerics, etc.) so hot game/mod code gets
# native arm64 performance for BCL operations while game/mod code stays 100% patchable.
echo "::group::AOT-compile System.Private.CoreLib and hot BCL assemblies"
mkdir -p "$WORK/aot-out"
AOT_OBJS=()
AOT_SYMS=()

AOT_ARGS="static,asmonly,direct-icalls,full,interp,mtriple=arm64-ios"
AOT_ARGS+=",ntrampolines=16384,nrgctx-trampolines=16384,nimt-trampolines=2048"
AOT_ARGS+=",ngsharedvt-trampolines=16384,nftnptr-arg-trampolines=8192,nunbox-arbitrary-trampolines=4096"
AOT_ARGS+=",outfile=$WORK/aot-out/System.Private.CoreLib.dll.s"
"$AOT" --version || true
MONO_PATH="$NATIVE:$LIB" "$AOT" --aot="$AOT_ARGS" "$NATIVE/System.Private.CoreLib.dll"
"$CC" "${CFLAGS[@]}" -c "$WORK/aot-out/System.Private.CoreLib.dll.s" -o "$WORK/aot-out/System.Private.CoreLib.o"
AOT_OBJS+=("$WORK/aot-out/System.Private.CoreLib.o")
AOT_SYMS+=("mono_aot_module_System_Private_CoreLib_info")

EXTRA_AOT_DLLS=(
    System.Linq.dll
    System.Collections.dll
    System.Collections.Concurrent.dll
    System.Collections.Immutable.dll
    System.Collections.Specialized.dll
    System.Collections.NonGeneric.dll
    System.Text.Json.dll
    System.Text.RegularExpressions.dll
    System.Memory.dll
    System.Numerics.Vectors.dll
    System.Runtime.Numerics.dll
    System.Private.Uri.dll
    System.ObjectModel.dll
    System.ComponentModel.Primitives.dll
    System.Text.Encodings.Web.dll
    System.Threading.Channels.dll
)
for dll in "${EXTRA_AOT_DLLS[@]}"; do
    src_dll="$LIB/$dll"
    [ -f "$src_dll" ] || { echo "missing BCL assembly for AOT: $src_dll" >&2; exit 1; }
    base="${dll%.dll}"
    asm_out="$WORK/aot-out/${dll}.s"
    obj_out="$WORK/aot-out/${base}.o"
    echo "AOT-compiling $dll..."
    MONO_PATH="$NATIVE:$LIB" "$AOT" \
        --aot="static,asmonly,direct-icalls,full,interp,mtriple=arm64-ios,outfile=$asm_out" \
        "$src_dll"
    "$CC" "${CFLAGS[@]}" -c "$asm_out" -o "$obj_out"
    sym="$(nm -gU "$obj_out" | awk '$3 ~ /^_mono_aot_module_.*_info$/ { sub(/^_/, "", $3); print $3; exit }')"
    [ -n "$sym" ] || { echo "failed to find mono_aot_module_*_info symbol in $obj_out" >&2; exit 1; }
    AOT_OBJS+=("$obj_out")
    AOT_SYMS+=("$sym")
done

{
    echo '#include <stddef.h>'
    echo 'extern void mono_aot_register_module(void **aot_info);'
    for sym in "${AOT_SYMS[@]}"; do
        echo "extern void *${sym};"
    done
    echo "const size_t sts2mono_aot_module_count = ${#AOT_SYMS[@]};"
    echo 'void sts2mono_register_aot_modules(void) {'
    for sym in "${AOT_SYMS[@]}"; do
        echo "    mono_aot_register_module((void **)${sym});"
    done
    echo '}'
} > "$WORK/aot_modules.c"
"$CC" "${CFLAGS[@]}" -O2 -c "$WORK/aot_modules.c" -o "$WORK/aot_modules.o"
echo "Compiled ${#AOT_SYMS[@]} AOT modules"
echo "::endgroup::"

# P/Invokes into these libraries are answered from a lookup table instead of
# dlopen, since the libraries are linked into the dylib itself.
echo "::group::native symbol table"
NATIVE_LIBS=(
    "$NATIVE/libSystem.Native.a"
    "$NATIVE/libSystem.IO.Compression.Native.a"
    "$NATIVE/libSystem.Security.Cryptography.Native.Apple.a"
)
for lib in "${NATIVE_LIBS[@]}"; do
    nm -gU "$lib" 2>/dev/null | awk '$2 == "T" { print $3 }'
done | sed 's/^_//' | grep -E '^(SystemNative_|CompressionNative_|Brotli|AppleCryptoNative_)' \
    | LC_ALL=C sort -u > "$WORK/native_syms.txt"
{
    echo '#include <stddef.h>'
    echo 'typedef struct { const char *name; void *fn; } bridge_sym;'
    while read -r s; do echo "extern void $s(void);"; done < "$WORK/native_syms.txt"
    echo 'const bridge_sym bridge_native_syms[] = {'
    while read -r s; do echo "    { \"$s\", (void *)$s },"; done < "$WORK/native_syms.txt"
    echo '};'
    echo 'const size_t bridge_native_syms_count = sizeof bridge_native_syms / sizeof bridge_native_syms[0];'
} > "$WORK/native_syms.c"
echo "$(wc -l < "$WORK/native_syms.txt") native functions"
echo "::endgroup::"

echo "::group::compile SwiftUI Steam Workshop & Mod Manager"
WORKSHOP_C_OBJS=()
for csrc in "$ROOT/src/workshop/SwiftSteam/chunk_zip.c" \
            "$ROOT/src/workshop/SwiftSteam/lzma_shim.c" \
            "$ROOT/src/workshop/SwiftSteam/zstd_edu.c"; do
    base="$(basename "$csrc" .c)"
    obj="$WORK/workshop_${base}.o"
    "$CC" "${CFLAGS[@]}" -O2 -I "$ROOT/src/workshop/SwiftSteam" -c "$csrc" -o "$obj"
    WORKSHOP_C_OBJS+=("$obj")
done

SWIFT_FILES=()
while IFS= read -r f; do
    SWIFT_FILES+=("$f")
done < <(find "$ROOT/src/workshop" -name '*.swift' | LC_ALL=C sort)
echo "Compiling ${#SWIFT_FILES[@]} Swift files for StS2Workshop..."
"$SWIFTC" \
    -sdk "$SDK" \
    -target "arm64-apple-ios${MIN_IOS}" \
    -swift-version 5 \
    -O \
    -whole-module-optimization \
    -parse-as-library \
    -module-name StS2Workshop \
    -import-objc-header "$ROOT/src/workshop/StS2Workshop-Bridging-Header.h" \
    -I "$ROOT/src/workshop/SwiftSteam" \
    -emit-object \
    -o "$WORK/workshop_swift.o" \
    "${SWIFT_FILES[@]}"
echo "::endgroup::"

echo "::group::compile and link"
"$CC" "${CFLAGS[@]}" -fobjc-arc -O2 -Wall -I "$NATIVE/include/mono-2.0" \
    -DBRIDGE_VERSION="\"$BRIDGE_VERSION\"" -DRUNTIME_VERSION="\"$NET_VERSION+sts2mono\"" \
    -c "$ROOT/src/bridge.m" -o "$WORK/bridge.o"
"$CC" "${CFLAGS[@]}" -O2 -c "$WORK/native_syms.c" -o "$WORK/native_syms.o"

SWIFT_TOOLCHAIN_LIB="$(dirname "$SWIFTC")/../lib/swift/iphoneos"
"$CC" "${CFLAGS[@]}" -dynamiclib -o "$OUT/StS2Mono.dylib" -install_name @rpath/StS2Mono.dylib \
    "$WORK/bridge.o" "$WORK/native_syms.o" "$WORK/aot_modules.o" "${AOT_OBJS[@]}" \
    "$WORK/workshop_swift.o" "${WORKSHOP_C_OBJS[@]}" \
    "$MONO_LIB/libmonosgen-2.0.a" \
    "$MONO_LIB/libmono-component-marshal-ilgen-static.a" \
    "$MONO_LIB/libmono-component-hot_reload-stub-static.a" \
    "$MONO_LIB/libmono-component-debugger-stub-static.a" \
    "$MONO_LIB/libmono-component-diagnostics_tracing-stub-static.a" \
    "${NATIVE_LIBS[@]}" \
    -L "$SDK/usr/lib/swift" -L "$SWIFT_TOOLCHAIN_LIB" -Wl,-rpath,/usr/lib/swift \
    -framework Foundation -framework Security -framework CryptoKit -framework Network -framework UIKit \
    -framework QuartzCore -framework SwiftUI -framework Combine -framework CoreImage -framework WebKit \
    -lc++ -lz -llzma -lcompression -liconv
codesign --force --sign - "$OUT/StS2Mono.dylib"
echo "::endgroup::"

echo "::group::check the result"
otool -L "$OUT/StS2Mono.dylib"
EXPORTS="$(nm -gU "$OUT/StS2Mono.dylib" | grep -E ' _(coreclr_initialize|coreclr_create_delegate|mono_aot_module_System_Private_CoreLib_info|mono_interp_redirect_method|sts2mono_open_workshop_ui|sts2mono_sync_workshop_mods|sts2mono_set_preferred_fps)$')"
echo "$EXPORTS"
[ "$(echo "$EXPORTS" | wc -l)" -eq 7 ] || { echo "missing exports" >&2; exit 1; }
echo "::endgroup::"

# The managed side must be this exact CoreLib: the AOT image is tied to it.
cp "$NATIVE/System.Private.CoreLib.dll" "$OUT/dotnet/"
cp "$LIB/"*.dll "$OUT/dotnet/"
cp "$HARMONY_OUT/0Harmony.dll" "$HARMONY_OUT/StS2Mono.Harmony.dll" "$HARMONY_OUT/StS2Mono.Harmony.pdb" "$OUT/dotnet/"
echo "$NET_VERSION" > "$OUT/dotnet/RUNTIME_VERSION.txt"
cp "$MONO_BUILD/SOURCE.txt" "$OUT/MONO_SOURCE.txt"
ls -la "$OUT"
du -sh "$OUT/StS2Mono.dylib" "$OUT/dotnet"
