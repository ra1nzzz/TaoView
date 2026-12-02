#pragma once
#include "magic_contracts.h"
#include <string>

namespace tao::magic {

struct MagicValidationResult {
    MagicOutcome outcome = MagicOutcome::Invalid;
    MagicCompiledPlan plan{};
    std::string errorMessage;
};

// Strict manifest validator & compiler matching v2.4 MagicValidator:
// - Rejects duplicate JSON keys at any object level
// - Rejects unknown top-level fields
// - Requires schemaVersion == "magic-widget-v1"
// - Normalizes unknown icons to "Sparkles"
// - Caps <= 16 children per container and <= 80 total nodes
// - Overwrites external `id` with host-assigned 32-char lowercase hex GUID
// - Derives `clock` capability when timer state vars exist
MagicValidationResult ValidateAndCompileManifest(const std::string& rawJson, const std::string& assignedWidgetIdHex) noexcept;

// SSRF public HTTPS URI allowlist (blocks http://, non-443 ports, IP literals, localhost, .local, userinfo)
bool TryValidatePublicHttpsUri(const std::string& rawUrl, std::string* outHost = nullptr, std::string* outErr = nullptr) noexcept;

// Generates a 32-char lowercase hex GUID via BCryptGenRandom
std::string GenerateWidgetIdHex() noexcept;

} // namespace tao::magic
