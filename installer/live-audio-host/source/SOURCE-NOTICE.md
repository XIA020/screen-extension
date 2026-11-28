# Corresponding Source & GPL-3.0 Notice (`live-audio-host`)

This `live-audio-host` runtime packages a modified build of **Sunshine**, which is licensed under the **GNU General Public License v3.0 (GPL-3.0)**. The complete license text is provided in `../LICENSE`.

## Upstream Baseline

- Repository: `https://github.com/SunshineStream/Sunshine`
- Tag: `v2026.1123.40502`
- Pinned Commit: `cae70da9f71595aa07e7948b11175bb2f5134787`

## Corresponding Modification Patch

The exact full corresponding source diff applied on top of `SunshineStream/Sunshine@cae70da9f71595aa07e7948b11175bb2f5134787` is included alongside this notice at:

- `live-audio-host-integration-cae70da.patch`
  - Encoding: **UTF-8 (no BOM)**, LF line endings (directly applicable with `git apply --check` / `git apply`)
  - Scope: 16 files total — 15 modified upstream files (`docs/configuration.md`, `src/audio.*`, `src/config.*`, `src/confighttp.*`, `src/platform/common.h`, `src/platform/windows/audio.cpp`, `src/rtsp.*`, `src/stream.*`, `src_assets/...`) plus 1 added unit test file (`tests/unit/test_live_audio_integration.cpp`)
  - Size: `128,402` bytes
  - SHA-256: `86211F2626BDE5E5BBB235616C0EA5C269D6DDB4875E8CE5A2CF4B57CCC2116B`

Summary of changes in the patch:
- Opt-in `live_audio_source_switch` configuration option (default `disabled`, preserving legacy audio behavior).
- Session-scoped live audio source switching (`physical_loopback`, `explicit_sink`, `silence`) over a single Opus encoder without disconnecting or mutating Windows default audio endpoints (`IPolicyConfig`).
- Authenticated local-loopback-only HTTPS API (`GET` / `POST /api/session/audio-source`) with CSRF and input validation.
- Unit & end-to-end audio switching regression tests (`tests/unit/test_live_audio_integration.cpp`).

## Verification Hashes, Provenance & Build Configuration

- Unstripped verified build (`RelWithDebInfo`, `-DBUILD_WERROR=ON`, static Qt6 & static Boost):
  - Size: `347,916,238` bytes
  - SHA-256: `D61BDEFD2F6246BF523AB727D745A9C9C1A1C09C659D368CF90A7E471D37DA13`
- Stripped runtime binary (`strip --strip-unneeded`, 0 non-system static DLL imports; optional hardware encoder DLLs loaded dynamically):
  - Path: `../sunshine.exe`
  - Size: `72,164,084` bytes
  - SHA-256: `3C36DF6214CB5A7C055A2BCC7AC954762DF4849DB8041357A026BF22B5BBA814`
  - Provenance checks:
    - PE code/data sections (`.text`, `.data`, `.rdata`, `.idata`, `.edata`, `.pdata`, `.reloc`, `.rodata`, `.tls`, `.xdata`, `.bss`, `/4`) match the unstripped build byte-for-byte; 9 COFF debug sections are removed and `.rsrc` differs between the unstripped and stripped artifacts.
    - Embedded binary strings include `2026.1123.40502`, `cae70da9f71595aa07e7948b11175bb2f5134787`, `api/session/audio-source`, and `live_audio_source_switch`.
    - Running `sunshine.exe --version` from a directory containing `assets/` prints `Sunshine version: 2026.1123.40502 commit: cae70da9f71595aa07e7948b11175bb2f5134787` (`Package Publisher: TabletDisplay`).
- Accompanying unmodified `v2026.1123.40502` support tools and assets (`tools/`, `assets/`, `scripts/`, `zlib1.dll`) originate from `Sunshine-Windows-AMD64-lite.zip` (SHA-256 `0DDB632F1973E5E7431011EBD249F0930F8FB6E1F953591AC9F17DEE40D228A3`).

## Rebuilding From Source

1. Check out `SunshineStream/Sunshine` at exact commit `cae70da9f71595aa07e7948b11175bb2f5134787`.
2. Verify and apply the UTF-8 patch:
   - `git apply --check live-audio-host-integration-cae70da.patch`
   - `git apply live-audio-host-integration-cae70da.patch`
3. Configure with CMake + Ninja on MSYS2 UCRT64 (`-DBUILD_WERROR=ON -DCMAKE_BUILD_TYPE=RelWithDebInfo -DSUNSHINE_USE_STATIC_QT=ON -DBOOST_USE_STATIC=ON -DSUNSHINE_ASSETS_DIR=assets -DSUNSHINE_PUBLISHER_NAME=TabletDisplay`).
4. Build `sunshine` and strip unneeded symbols with `strip --strip-unneeded sunshine.exe`.
