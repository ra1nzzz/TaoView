#pragma once

namespace tao {
// Checks argv / GetCommandLineW for `--silent-run <cmd...>` BEFORE initializing COM/D3D/GUI.
// Returns true if `--silent-run` was handled (caller should immediately exit process with *outExitCode).
bool TryHandleSilentRunEarly(int* outExitCode) noexcept;
} // namespace tao
