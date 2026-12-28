# Changelog

All notable changes to the **WowUI VS Code Extension (`wowui-vscode`)** are documented in this file.

## [0.4.2] - 2026-12-28

Aligned with the **WowUI `0.1.21`** release.

### Added
- **Hardware Frosted-Glass `backdrop-filter: blur(<px>)` & `<AdmVirtualList />` Support (`MOB-10`)**: bundled `wowui-lsp` (`0.4.2`) and `wowui-preview-host` (`0.4.2`) add CSS `backdrop-filter` / `-webkit-backdrop-filter` completion, hover documentation, diagnostics, hot-reload evaluation, and live frosted-glass preview rendering.

### Fixed
- **Automatic CSS `font-weight` & `line-height` Live Preview Rendering (`FIX-28`, #29)**: `wowui-preview-host` now propagates direct and parent-inherited CSS `ComputedStyle.FontWeight` (`100..900`) and `ComputedStyle.LineHeight` into layout measurement and rendered paragraphs without requiring explicit `SetNodeTextStyle` calls.

## [0.4.1] - 2026-12-28

Aligned with the **WowUI `0.1.20`** release.

### Added
- **Mobile System-Bar Adaptation & `<AdmSystemBars />` Live Preview Support (`MOB-09`)**: bundled `wowui-lsp` (`0.4.1`) and `wowui-preview-host` (`0.4.1`) incorporate `<AdmSystemBars />` contract IntelliSense, `MobileSystemBarsStyle` / `UnderlayPaintHook` runtime preview support, seamless single-edge `AdmNavBar` / `AdmTabBar` rendering, and unified CSS half-leading text & single-line `<input>` vertical centering (`FIX-25`).

### Fixed
- Hardened `DesignTokenCatalog` static initialization ordering in `wowui-lsp` and multi-line CJK + Latin + trailing full-width punctuation line-wrapping (`FIX-24` / `MOB-09`).

## [0.4.0] - 2026-12-27

Aligned with the **WowUI `0.1.19`** release.

### Added
- **In-Process Stateful Roslyn Incremental Hot Compilation (`PRV-03`)**: unsaved edits to `<template>`, `<script>`, `@param`, `.wowui.cs`, `.css`/`.less`/`.svg`, and standalone zero-`.csproj` `.wowui` files compile directly in memory into interactive `LIVE` components without disk saves or `dotnet build`, preserving runtime-modified `Signal<T>` and Props state across recompiles.
- **Interactive Props & Signals Control Panel (`PRV-03`)**: collapsible side drawer (`Props (N · M*)`) supporting live `@param` & `Signal<T>` editing (boolean checkboxes, enum dropdowns, numeric inputs, color pickers, text inputs), filter search, per-property & full `↺ Reset`, focus-preserving incremental DOM updates, and click-to-reveal `.wowui` declaration lines across both `LIVE` and `STATIC AST` modes.
- **Intelligent Design-Time Hydration & Zero-PNG Vector Inspect Overlay (`PRV-02`)**: automatic ambient/DI synthesis, sample collection & overlay (`Modal`/`Drawer`/`Popover`/`Tooltip`) hydration across all 8 UI libraries, and instant DOM vector 4-layer box-model overlays (`preview/inspectHighlight`).

### Improved
- `PreviewAssemblyLoader` 16-slot LRU assembly & stylesheet cache pool, persistent `SkiaWasmRenderBackend` with 64-bit pixel hash deduplication, and `mtime`-aware `.exe`/`.dll` binary selection.

## [0.3.2] - 2026-12-19

Aligned with the **WowUI `0.2.0-beta.1`** ecosystem release.

### Added
- VS Code Marketplace & OpenVSX publishing readiness: MIT `LICENSE`, `CHANGELOG.md`, 128x128 RGBA brand `icon.png`, `galleryBanner`, `repository`, `homepage`, `bugs`, `keywords`, and `qna` metadata.
- Platform-specific OPC `.vsix` packaging (`--target <platform>`, e.g., `win32-x64`, `linux-x64`, `darwin-arm64`) with `<Identity TargetPlatform="..." />`, `<Icon>`, `<License>`, and optional `--bundle-preview <dir>` support for self-contained Live Preview binaries.
- Automated multi-platform Marketplace release workflow bundling Native AOT `wowui-lsp` per target OS.

### Improved
- Auto-incrementing strict 3-part SemVer local packaging with explicit `--version` / `--no-auto-version` release stamping without mutating tracked `package.json`.

## [0.3.1] - 2026-12-16

### Added
- Full/range/on-type formatting (`;`, `}`, `\n`), F2 symbol rename, code folding ranges, and document highlights via `wowui-lsp`.
- Auto-`@using` quick fixes and completion imports across `.wowui` and companion `.cs` files.
- Enhanced Live Preview split layouts: Open Preview Below (`wowui.openPreviewBelow`), Toggle Split Layout (`wowui.togglePreviewSplitLayout`), independent Close Preview (`wowui.closePreview`), `Auto (VS Code)` theme sync, and `Auto Fit` `ResizeObserver` viewport sizing.

## [0.3.0] - 2026-12-14

### Added
- Dual-mode Live Preview panel powered by `WowUI.PreviewHost`: live runtime rendering in shadow-copied unloadable `AssemblyLoadContext`, sub-50ms style/template hot-patching, zero-build Static AST fallback, Design Token theme/viewport/`[WowPreview]` scenario switching, and interactive box-model inspect-to-source reveal.

## [0.2.0] - 2026-12-10

### Added
- Shared Native AOT `wowui-lsp` LSP v2 incremental document sync (`textDocumentSync: 2`), live unsaved `.cs`/`.css`/`.less`/`.svg` companion sync, Design Token & LESS IntelliSense, bidirectional C# <-> `.wowui` definition/references, semantic tokens, document outline, and virtual projected C# (`.g.cs`) viewer.
- Canonical TextMate grammar (`source.wowui`), language configuration, code snippets, file nesting defaults, and F12 DevTools entry command.
