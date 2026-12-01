#include "backup_store.h"
#include "json_value.h"

namespace tao {

using json::JsonValue;

bool LoadBackupState(const wchar_t* backupPath, BackupState* out) noexcept {
    if (!out) return false;
    *out = BackupState{};
    if (!backupPath || !*backupPath) return false;

    JsonValue doc;
    bool notFound = false;
    if (!json::ReadJsonFile(backupPath, &doc, &notFound)) {
        return notFound; // fresh missing backup.json returns defaults cleanly
    }
    if (!doc.IsObject()) return false;

    if (const JsonValue* tb = doc.Find("OriginalTaskbarAutoHide"); tb && tb->IsBool()) {
        out->hasOriginalTaskbarAutoHide = true;
        out->originalTaskbarAutoHide = tb->boolVal;
    }
    if (const JsonValue* di = doc.Find("OriginalDesktopIconsVisible"); di && di->IsBool()) {
        out->hasOriginalDesktopIconsVisible = true;
        out->originalDesktopIconsVisible = di->boolVal;
    }
    return true;
}

bool SaveBackupState(const wchar_t* backupPath, const BackupState& state) noexcept {
    if (!backupPath || !*backupPath) return false;

    JsonValue doc = JsonValue::MakeObject();
    bool notFound = false;
    if (!json::ReadJsonFile(backupPath, &doc, &notFound) && !notFound) {
        doc = JsonValue::MakeObject();
    }
    if (!doc.IsObject()) doc = JsonValue::MakeObject();

    doc.Set("OriginalTaskbarAutoHide",
            state.hasOriginalTaskbarAutoHide ? JsonValue::MakeBool(state.originalTaskbarAutoHide) : JsonValue::MakeNull());
    doc.Set("OriginalDesktopIconsVisible",
            state.hasOriginalDesktopIconsVisible ? JsonValue::MakeBool(state.originalDesktopIconsVisible) : JsonValue::MakeNull());

    return json::WriteJsonFileAtomic(backupPath, doc, 2);
}

} // namespace tao
