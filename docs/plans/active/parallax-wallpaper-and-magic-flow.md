# Plan: 魔法面板生成流优化 + 3D 视差壁纸管线 (retroactive adoption-time documentation)

- Status: PENDING-APPROVAL
- Owner: user (human)
- Authored: 2026-12-11 by dev_agent (retroactive, gate-adoption commit)

## Scope (touched boundaries)
- src/TaoView/Controls/ParallaxCompositor.cs (new)
- src/TaoView/Controls/Magic/MaterializeShimmerControl.cs (new)
- src/TaoView/Models/Wallpaper/ (new)
- src/TaoView/Services/Wallpaper/ (new)
- src/TaoView/Views/{WallpaperWindow,MagicStudioWindow,WidgetsWindow,SettingsWindow}*
- src/TaoView/Services/{ShellCoordinator,TaoViewServices,ITaoViewServices}.cs
- .yt-gate.json (gate adoption baseline — Tier-0 control plane)
- tests/MagicCoreSelfTest/Program.cs (+11 tests), tests/held-out/

## Delivered
1. Generation flow: shape-accurate pre-rendered skeleton + Gemini-style shimmer + auto-commit + desktop materialize reveal (no manual confirm).
2. 3D parallax wallpapers: drag-in auto-prompt on creator card + studio; layer-decomposition pipeline adapted from banana3-25d-parallax; frequency-based autonomous layer motion + mouse response.
3. Pipeline: agy/codex native image-gen + Real-ESRGAN (sha256-pinned, behaviorally verified 220→440 upscale) + unsharp + auto scene synthesis; settings-panel gallery for manage/switch.

## Known residual risks
- Live agy/codex E2E untested: Google cloudcode endpoint unreachable from this network (evidence in session log).
- Independent-context verifier not engaged (disclosed in coverage.json).

## Rollback
git revert of this working diff; delete %LOCALAPPDATA%/TaoView/tools/realesrgan and ParallaxWallpapers directory.
