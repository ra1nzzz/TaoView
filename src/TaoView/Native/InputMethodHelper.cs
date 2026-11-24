using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Pure Win32 TSF COM (ITfInputProcessorProfileMgr + ITfInputProcessorProfiles) + HKL + IMM32 helper (#242):
/// - Enumerates ALL enabled Windows 11 input methods (Microsoft Pinyin, WeChat, Sogou, Rime, English keyboards, etc.).
/// - Queries real active profile + Chinese/English conversion state on the target foreground window.
/// - Switches input methods reliably via ITfInputProcessorProfileMgr.ActivateProfile(TF_IPPMF_FORSESSION |
///   TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE) + WM_INPUTLANGCHANGEREQUEST + focus restore to last app window.
/// - Switches Chinese/English conversion mode via IMM32 IMC_SETCONVERSIONMODE / IMC_SETOPENSTATUS.
/// </summary>
public static class InputMethodHelper
{
    private const uint TF_PROFILETYPE_INPUTPROCESSOR = 0x00000001;
    private const uint TF_PROFILETYPE_KEYBOARDLAYOUT = 0x00000002;

    private const uint TF_IPP_FLAG_ACTIVE = 0x00000001;
    private const uint TF_IPP_FLAG_ENABLED = 0x00000002;
    private const uint TF_IPP_FLAG_SUBSTITUTEDBYINPUTPROCESSOR = 0x00000004;

    private const uint TF_IPPMF_FORSESSION = 0x20000000;
    private const uint TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE = 0x00000004;

    private const int WM_INPUTLANGCHANGEREQUEST = 0x0050;
    private const int IMC_GETCONVERSIONMODE = 0x0001;
    private const int IMC_SETCONVERSIONMODE = 0x0002;
    private const int IMC_GETOPENSTATUS = 0x0005;
    private const int IMC_SETOPENSTATUS = 0x0006;
    private const long IME_CMODE_NATIVE = 0x0001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private static readonly Guid GUID_TFCAT_TIP_KEYBOARD = new("34745C63-B2F0-4784-8B67-5E12C8701A31");
    private static readonly Guid IID_ITfInputProcessorProfileMgr = new("71C6E74C-0F28-11D8-A82A-00065B84435C");
    private static readonly Guid IID_ITfInputProcessorProfiles = new("1F02B6C5-7842-4EE6-8A0B-9A24183A95CA");

    [StructLayout(LayoutKind.Sequential)]
    private struct TF_INPUTPROCESSORPROFILE
    {
        public uint dwProfileType;
        public ushort langid;
        public Guid clsid;
        public Guid guidProfile;
        public Guid catid;
        public nint hklSubstitute;
        public uint dwCaps;
        public nint hkl;
        public uint dwFlags;
    }

    [ComImport]
    [Guid("71C6E74D-0F28-11D8-A82A-00065B84435C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumTfInputProcessorProfiles
    {
        [PreserveSig]
        int Clone(out IEnumTfInputProcessorProfiles ppEnum);

        [PreserveSig]
        int Next(uint ulCount, out TF_INPUTPROCESSORPROFILE pProfile, out uint pcFetch);

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int Skip(uint ulCount);
    }

    [ComImport]
    [Guid("71C6E74C-0F28-11D8-A82A-00065B84435C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfInputProcessorProfileMgr
    {
        [PreserveSig]
        int ActivateProfile(uint dwProfileType, ushort langid, in Guid clsid, in Guid guidProfile, nint hkl, uint dwFlags);

        [PreserveSig]
        int DeactivateProfile(uint dwProfileType, ushort langid, in Guid clsid, in Guid guidProfile, nint hkl, uint dwFlags);

        [PreserveSig]
        int GetProfile(uint dwProfileType, ushort langid, in Guid clsid, in Guid guidProfile, nint hkl, out TF_INPUTPROCESSORPROFILE pProfile);

        [PreserveSig]
        int EnumProfiles(ushort langid, out IEnumTfInputProcessorProfiles ppEnum);

        [PreserveSig]
        int ReleaseInputProcessor(in Guid rclsid, uint dwFlags);

        [PreserveSig]
        int RegisterProfile(in Guid rclsid, ushort langid, in Guid guidProfile, [MarshalAs(UnmanagedType.LPWStr)] string pchDesc, uint cchDesc, [MarshalAs(UnmanagedType.LPWStr)] string pchIconFile, uint cchFile, uint uIconIndex, nint hklsubstitute, uint dwPreferredLayout, [MarshalAs(UnmanagedType.Bool)] bool bEnabledByDefault, uint dwFlags);

        [PreserveSig]
        int UnregisterProfile(in Guid rclsid, ushort langid, in Guid guidProfile, uint dwFlags);

        [PreserveSig]
        int GetActiveProfile(in Guid catid, out TF_INPUTPROCESSORPROFILE pProfile);
    }

    [ComImport]
    [Guid("1F02B6C5-7842-4EE6-8A0B-9A24183A95CA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfInputProcessorProfiles
    {
        [PreserveSig] int Register(in Guid rclsid);
        [PreserveSig] int Unregister(in Guid rclsid);
        [PreserveSig] int AddLanguageProfile(in Guid rclsid, ushort langid, in Guid guidProfile, [MarshalAs(UnmanagedType.LPWStr)] string pchDesc, uint cchDesc, [MarshalAs(UnmanagedType.LPWStr)] string pchIconFile, uint cchFile, uint uIconIndex);
        [PreserveSig] int RemoveLanguageProfile(in Guid rclsid, ushort langid, in Guid guidProfile);
        [PreserveSig] int EnumInputProcessorInfo(out nint ppEnum);
        [PreserveSig] int GetDefaultLanguageProfile(ushort langid, in Guid catid, out Guid pclsid, out Guid pguidProfile);
        [PreserveSig] int SetDefaultLanguageProfile(ushort langid, in Guid rclsid, in Guid guidProfiles);
        [PreserveSig] int ActivateLanguageProfile(in Guid rclsid, ushort langid, in Guid guidProfiles);
        [PreserveSig] int GetActiveLanguageProfile(in Guid rclsid, out ushort plangid, out Guid pguidProfile);
        [PreserveSig] int GetLanguageProfileDescription(in Guid rclsid, ushort langid, in Guid guidProfile, [MarshalAs(UnmanagedType.BStr)] out string pbstrProfile);
        [PreserveSig] int GetCurrentLanguage(out ushort plangid);
        [PreserveSig] int ChangeCurrentLanguage(ushort langid);
        [PreserveSig] int GetLanguageList(out nint ppLangId, out uint pulCount);
        [PreserveSig] int EnumLanguageProfiles(ushort langid, out nint ppEnum);
        [PreserveSig] int EnableLanguageProfile(in Guid rclsid, ushort langid, in Guid guidProfile, [MarshalAs(UnmanagedType.Bool)] bool fEnable);
        [PreserveSig] int IsEnabledLanguageProfile(in Guid rclsid, ushort langid, in Guid guidProfile, [MarshalAs(UnmanagedType.Bool)] out bool pfEnable);
        [PreserveSig] int EnableLanguageProfileByDefault(in Guid rclsid, ushort langid, in Guid guidProfile, [MarshalAs(UnmanagedType.Bool)] bool fEnable);
        [PreserveSig] int SubstituteKeyboardLayout(in Guid rclsid, ushort langid, in Guid guidProfile, nint hKL);
    }

    [DllImport("msctf.dll", ExactSpelling = true)]
    private static extern int TF_CreateInputProcessorProfiles([MarshalAs(UnmanagedType.IUnknown)] out object? ppipr);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int nBuff, [Out] nint[]? lpList);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hWnd, int msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("imm32.dll")]
    private static extern nint ImmGetDefaultIMEWnd(nint hWnd);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, nint ppvReserved);

    /// <summary>
    /// Collects all enabled TSF input methods + keyboard layouts and resolves the active state for targetHwnd.
    /// Always safe to call from any apartment (auto-marshals COM calls to STA when needed).
    /// </summary>
    public static InputMethodSnapshot QuerySnapshot(nint targetHwnd)
    {
        return RunOnSta(() => QuerySnapshotSta(targetHwnd));
    }

    /// <summary>
    /// Activates the specified profile globally in the Windows session and posts WM_INPUTLANGCHANGEREQUEST
    /// to targetHwnd, restoring keyboard focus back to targetHwnd so the user can type immediately.
    /// </summary>
    public static bool ActivateProfile(InputMethodProfile profile, nint targetHwnd)
    {
        return RunOnSta(() => ActivateProfileSta(profile, targetHwnd));
    }

    /// <summary>
    /// Switches Chinese/English conversion mode (IME_CMODE_NATIVE) on the active IME of targetHwnd.
    /// </summary>
    public static bool SetChineseNativeMode(bool chineseMode, nint targetHwnd)
    {
        try
        {
            nint hwnd = ResolveValidTargetHwnd(targetHwnd);
            if (hwnd == 0) return false;

            nint imeWnd = ImmGetDefaultIMEWnd(hwnd);
            if (imeWnd == 0) return false;

            long currentConv = 0;
            if (SendMessageTimeoutW(imeWnd, Win32Constants.WM_IME_CONTROL, IMC_GETCONVERSIONMODE, 0, SMTO_ABORTIFHUNG, 100, out nint convPtr) != 0)
            {
                currentConv = convPtr.ToInt64();
            }

            if (chineseMode)
            {
                // Ensure IME is open first so native conversion sticks on Microsoft Pinyin / WeChat / Sogou
                SendMessageTimeoutW(imeWnd, Win32Constants.WM_IME_CONTROL, IMC_SETOPENSTATUS, 1, SMTO_ABORTIFHUNG, 100, out _);
            }

            long nextConv = chineseMode ? (currentConv | IME_CMODE_NATIVE) : (currentConv & ~IME_CMODE_NATIVE);
            SendMessageTimeoutW(imeWnd, Win32Constants.WM_IME_CONTROL, IMC_SETCONVERSIONMODE, (nint)nextConv, SMTO_ABORTIFHUNG, 100, out _);

            RestoreFocusSafe(hwnd);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads concise ImeStatus for TopBar telemetry polling.
    /// </summary>
    public static ImeStatus SampleCompactStatus(nint targetHwnd)
    {
        try
        {
            var snap = QuerySnapshot(targetHwnd);
            return new ImeStatus
            {
                LangCode = snap.ActiveProfile?.LanguageTag ?? (snap.IsChineseLanguage ? "zh-CN" : "en-US"),
                ShortLabel = snap.ActiveShortLabel,
                FullName = snap.ActiveDisplayName,
                ProfileName = snap.ActiveDisplayName,
                IsChinese = snap.IsChineseNativeMode,
                IsChineseLanguage = snap.IsChineseLanguage
            };
        }
        catch
        {
            return new ImeStatus();
        }
    }

    private static InputMethodSnapshot QuerySnapshotSta(nint targetHwnd)
    {
        nint validHwnd = ResolveValidTargetHwnd(targetHwnd);
        uint targetTid = validHwnd != 0 ? GetWindowThreadProcessId(validHwnd, out _) : 0;
        nint targetHkl = GetKeyboardLayout(targetTid);
        ushort targetLangId = (ushort)(targetHkl.ToInt64() & 0xFFFF);

        var profiles = new List<InputMethodProfile>();
        var dedupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        object? rawObj = null;
        try
        {
            ITfInputProcessorProfileMgr? mgr = null;
            ITfInputProcessorProfiles? ipp = null;
            TF_INPUTPROCESSORPROFILE activeTsf = default;
            bool hasActiveTsf = false;

            if (TF_CreateInputProcessorProfiles(out rawObj) == 0 && rawObj is not null)
            {
                mgr = rawObj as ITfInputProcessorProfileMgr;
                ipp = rawObj as ITfInputProcessorProfiles;
                hasActiveTsf = mgr is not null && mgr.GetActiveProfile(in GUID_TFCAT_TIP_KEYBOARD, out activeTsf) == 0;
            }

            // 1. Primary source: Windows 10/11 ordered User Profile (HKCU\Control Panel\International\User Profile)
            //    Enumerates ALL enabled TSF TIPs (Microsoft Pinyin, WeChat, Sogou, Rime) & Keyboard Layouts in exact
            //    user-configured order, even from non-GUI/background threads where EnumProfiles omits TIPs.
            CollectFromUserProfileRegistry(mgr, ipp, hasActiveTsf, activeTsf, targetHkl, profiles, dedupKeys);

            // 2. Supplement from live TSF EnumProfiles(0) (captures any runtime-loaded profiles not in User Profile)
            if (mgr is not null && mgr.EnumProfiles(0, out var enumerator) == 0 && enumerator is not null)
            {
                try
                {
                    while (enumerator.Next(1, out var raw, out uint fetched) == 0 && fetched == 1)
                    {
                        if ((raw.dwFlags & TF_IPP_FLAG_ENABLED) == 0) continue;

                        if (raw.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR)
                        {
                            if (!IsKeyboardTipCategory(raw.catid)) continue;

                            string id = BuildProfileId(raw.dwProfileType, raw.langid, raw.clsid, raw.guidProfile, raw.hkl);
                            if (!dedupKeys.Add(id)) continue;

                            var culture = TryGetCulture(raw.langid);
                            string desc = ResolveTipDisplayName(ipp, raw.clsid, raw.langid, raw.guidProfile, culture);
                            bool isZh = IsChineseCulture(culture, raw.langid);
                            bool isActive =
                                (raw.dwFlags & TF_IPP_FLAG_ACTIVE) != 0 ||
                                (hasActiveTsf &&
                                 activeTsf.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR &&
                                 activeTsf.langid == raw.langid &&
                                 activeTsf.clsid == raw.clsid &&
                                 activeTsf.guidProfile == raw.guidProfile);

                            profiles.Add(new InputMethodProfile(
                                Id: id,
                                ProfileType: raw.dwProfileType,
                                LangId: raw.langid,
                                Clsid: raw.clsid,
                                GuidProfile: raw.guidProfile,
                                Hkl: raw.hkl != 0 ? raw.hkl : raw.hklSubstitute,
                                DisplayName: desc,
                                ShortBadge: ComputeShortBadge(desc, culture, isZh),
                                LanguageTag: culture?.Name ?? $"0x{raw.langid:X4}",
                                IsChineseLanguage: isZh,
                                IsActive: isActive));
                        }
                        else if (raw.dwProfileType == TF_PROFILETYPE_KEYBOARDLAYOUT)
                        {
                            if ((raw.dwFlags & TF_IPP_FLAG_SUBSTITUTEDBYINPUTPROCESSOR) != 0) continue;
                            // Skip phantom default keyboard layout if this language already has explicit TIPs from User Profile
                            if (profiles.Any(p => p.LangId == raw.langid && p.ProfileType == TF_PROFILETYPE_INPUTPROCESSOR))
                                continue;

                            string id = BuildProfileId(raw.dwProfileType, raw.langid, Guid.Empty, Guid.Empty, raw.hkl);
                            if (!dedupKeys.Add(id)) continue;

                            var culture = TryGetCulture(raw.langid);
                            string desc = ResolveKeyboardLayoutDisplayName(raw.hkl, culture);
                            bool isZh = IsChineseCulture(culture, raw.langid);
                            bool isActive =
                                (raw.dwFlags & TF_IPP_FLAG_ACTIVE) != 0 ||
                                (hasActiveTsf &&
                                 activeTsf.dwProfileType == TF_PROFILETYPE_KEYBOARDLAYOUT &&
                                 activeTsf.langid == raw.langid &&
                                 activeTsf.hkl == raw.hkl);

                            profiles.Add(new InputMethodProfile(
                                Id: id,
                                ProfileType: raw.dwProfileType,
                                LangId: raw.langid,
                                Clsid: Guid.Empty,
                                GuidProfile: Guid.Empty,
                                Hkl: raw.hkl,
                                DisplayName: desc,
                                ShortBadge: ComputeShortBadge(desc, culture, isZh),
                                LanguageTag: culture?.Name ?? $"0x{raw.langid:X4}",
                                IsChineseLanguage: isZh,
                                IsActive: isActive));
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(enumerator);
                }
            }
        }
        catch { }
        finally
        {
            if (rawObj is not null)
            {
                try { Marshal.ReleaseComObject(rawObj); } catch { }
            }
        }

        // Fallback to HKL keyboard layout list if TSF returned empty
        if (profiles.Count == 0)
        {
            int count = GetKeyboardLayoutList(0, null);
            if (count > 0 && count <= 32)
            {
                var hkls = new nint[count];
                int got = GetKeyboardLayoutList(count, hkls);
                for (int i = 0; i < got; i++)
                {
                    nint hkl = hkls[i];
                    ushort langId = (ushort)(hkl.ToInt64() & 0xFFFF);
                    var culture = TryGetCulture(langId);
                    string desc = ResolveKeyboardLayoutDisplayName(hkl, culture);
                    bool isZh = IsChineseCulture(culture, langId);
                    string id = BuildProfileId(TF_PROFILETYPE_KEYBOARDLAYOUT, langId, Guid.Empty, Guid.Empty, hkl);
                    if (!dedupKeys.Add(id)) continue;

                    profiles.Add(new InputMethodProfile(
                        Id: id,
                        ProfileType: TF_PROFILETYPE_KEYBOARDLAYOUT,
                        LangId: langId,
                        Clsid: Guid.Empty,
                        GuidProfile: Guid.Empty,
                        Hkl: hkl,
                        DisplayName: desc,
                        ShortBadge: ComputeShortBadge(desc, culture, isZh),
                        LanguageTag: culture?.Name ?? $"0x{langId:X4}",
                        IsChineseLanguage: isZh,
                        IsActive: hkl == targetHkl));
                }
            }
        }

        // Reconcile active marker with targetHwnd's actual thread keyboard layout when TSF thread differs
        var activeProfile = profiles.FirstOrDefault(p => p.IsActive);
        if (targetLangId != 0 && (activeProfile is null || activeProfile.LangId != targetLangId))
        {
            var matchedByHkl = profiles.FirstOrDefault(p => p.Hkl != 0 && p.Hkl == targetHkl)
                ?? profiles.FirstOrDefault(p => p.LangId == targetLangId && p.IsActive)
                ?? profiles.FirstOrDefault(p => p.LangId == targetLangId);
            if (matchedByHkl is not null)
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    bool nowActive = profiles[i].Id == matchedByHkl.Id;
                    if (profiles[i].IsActive != nowActive)
                        profiles[i] = profiles[i] with { IsActive = nowActive };
                }
                activeProfile = profiles.FirstOrDefault(p => p.IsActive);
            }
        }

        // Guarantee single-active invariant: at most 1 profile may be marked IsActive == true
        EnforceSingleActiveProfile(profiles);
        activeProfile = profiles.FirstOrDefault(p => p.IsActive);

        bool isZhLang = activeProfile?.IsChineseLanguage ?? IsChineseCulture(TryGetCulture(targetLangId), targetLangId);
        bool isZhNative = isZhLang;

        if (isZhLang && validHwnd != 0)
        {
            isZhNative = ReadChineseNativeMode(validHwnd, fallback: true);
        }

        string shortLabel = isZhLang
            ? (isZhNative ? "中" : "英")
            : (activeProfile?.ShortBadge ?? "EN");

        string displayName = activeProfile?.DisplayName ?? (isZhLang ? "中文输入法" : "English");

        return new InputMethodSnapshot(
            Profiles: profiles,
            ActiveProfile: activeProfile,
            ActiveShortLabel: shortLabel,
            ActiveDisplayName: displayName,
            IsChineseLanguage: isZhLang,
            IsChineseNativeMode: isZhNative,
            TargetForegroundHwnd: validHwnd);
    }

    private static void CollectFromUserProfileRegistry(
        ITfInputProcessorProfileMgr? mgr,
        ITfInputProcessorProfiles? ipp,
        bool hasActiveTsf,
        TF_INPUTPROCESSORPROFILE activeTsf,
        nint targetHkl,
        List<InputMethodProfile> profiles,
        HashSet<string> dedupKeys)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile");
            if (root is null) return;

            var langTags = root.GetValue("Languages") as string[] ?? root.GetSubKeyNames();
            foreach (string langTag in langTags)
            {
                if (string.IsNullOrWhiteSpace(langTag)) continue;
                using var langKey = root.OpenSubKey(langTag);
                if (langKey is null) continue;

                var orderedEntries = new List<(int Order, string Name)>();
                foreach (string valName in langKey.GetValueNames())
                {
                    if (valName.Length < 10 || valName[4] != ':') continue;
                    int order = langKey.GetValue(valName) is int iVal ? iVal : 999;
                    orderedEntries.Add((order, valName));
                }

                foreach (var (_, entryName) in orderedEntries.OrderBy(e => e.Order))
                {
                    if (!ushort.TryParse(entryName[..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort langId))
                        continue;

                    string spec = entryName[5..].Trim();
                    var culture = TryGetCulture(langId);
                    bool isZh = IsChineseCulture(culture, langId);

                    // Format A: "{clsid}{guidProfile}" -> TSF TIP
                    if (spec.StartsWith('{') && spec.EndsWith('}'))
                    {
                        int split = spec.IndexOf("}{", StringComparison.Ordinal);
                        if (split <= 0) continue;
                        string clsidStr = spec[..(split + 1)];
                        string profStr = spec[(split + 1)..];
                        if (!Guid.TryParse(clsidStr, out Guid clsid) || !Guid.TryParse(profStr, out Guid guidProfile))
                            continue;

                        string id = BuildProfileId(TF_PROFILETYPE_INPUTPROCESSOR, langId, clsid, guidProfile, 0);
                        if (!dedupKeys.Add(id)) continue;

                        nint hkl = 0;
                        bool isActive = hasActiveTsf &&
                                        activeTsf.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR &&
                                        activeTsf.langid == langId &&
                                        activeTsf.clsid == clsid &&
                                        activeTsf.guidProfile == guidProfile;

                        if (mgr is not null)
                        {
                            try
                            {
                                if (mgr.GetProfile(TF_PROFILETYPE_INPUTPROCESSOR, langId, in clsid, in guidProfile, 0, out var rawProf) == 0)
                                {
                                    hkl = rawProf.hkl != 0 ? rawProf.hkl : rawProf.hklSubstitute;
                                    if ((rawProf.dwFlags & TF_IPP_FLAG_ACTIVE) != 0)
                                        isActive = true;
                                }
                            }
                            catch { }
                        }

                        string desc = ResolveTipDisplayName(ipp, clsid, langId, guidProfile, culture);
                        profiles.Add(new InputMethodProfile(
                            Id: id,
                            ProfileType: TF_PROFILETYPE_INPUTPROCESSOR,
                            LangId: langId,
                            Clsid: clsid,
                            GuidProfile: guidProfile,
                            Hkl: hkl,
                            DisplayName: desc,
                            ShortBadge: ComputeShortBadge(desc, culture, isZh),
                            LanguageTag: culture?.Name ?? langTag,
                            IsChineseLanguage: isZh,
                            IsActive: isActive));
                    }
                    // Format B: 8-hex KLID -> Keyboard Layout
                    else if (spec.Length == 8 && uint.TryParse(spec, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint klidVal))
                    {
                        uint deviceId = (klidVal & 0xFFFF) != 0 ? (klidVal & 0xFFFF) : langId;
                        nint hkl = (nint)(((long)deviceId << 16) | langId);
                        string id = BuildProfileId(TF_PROFILETYPE_KEYBOARDLAYOUT, langId, Guid.Empty, Guid.Empty, hkl);
                        if (!dedupKeys.Add(id)) continue;

                        bool isActive =
                            (hasActiveTsf && activeTsf.dwProfileType == TF_PROFILETYPE_KEYBOARDLAYOUT && activeTsf.langid == langId && activeTsf.hkl == hkl) ||
                            hkl == targetHkl;

                        string desc = ResolveKeyboardLayoutDisplayName(hkl, culture);
                        profiles.Add(new InputMethodProfile(
                            Id: id,
                            ProfileType: TF_PROFILETYPE_KEYBOARDLAYOUT,
                            LangId: langId,
                            Clsid: Guid.Empty,
                            GuidProfile: Guid.Empty,
                            Hkl: hkl,
                            DisplayName: desc,
                            ShortBadge: ComputeShortBadge(desc, culture, isZh),
                            LanguageTag: culture?.Name ?? langTag,
                            IsChineseLanguage: isZh,
                            IsActive: isActive));
                    }
                }
            }
        }
        catch { }
    }

    private static string ResolveTipDisplayName(
        ITfInputProcessorProfiles? ipp,
        Guid clsid,
        ushort langId,
        Guid guidProfile,
        CultureInfo? culture)
    {
        if (ipp is not null)
        {
            try
            {
                if (ipp.GetLanguageProfileDescription(in clsid, langId, in guidProfile, out var bstr) == 0 &&
                    !string.IsNullOrWhiteSpace(bstr))
                {
                    return bstr.Trim();
                }
            }
            catch { }
        }

        // Fallback to HKLM\SOFTWARE\Microsoft\CTF\TIP\{clsid}\LanguageProfile\0x{langId:08X}\{guidProfile}
        try
        {
            string regPath = $@"SOFTWARE\Microsoft\CTF\TIP\{clsid:B}\LanguageProfile\0x{langId:08X}\{guidProfile:B}";
            using var key = Registry.LocalMachine.OpenSubKey(regPath);
            if (key is not null)
            {
                if (key.GetValue("Display Description") is string indirect && !string.IsNullOrWhiteSpace(indirect))
                {
                    if (indirect.StartsWith('@'))
                    {
                        var sb = new StringBuilder(256);
                        if (SHLoadIndirectString(indirect, sb, sb.Capacity, 0) == 0 && sb.Length > 0)
                            return sb.ToString().Trim();
                    }
                    else
                    {
                        return indirect.Trim();
                    }
                }
                if (key.GetValue("Description") is string desc && !string.IsNullOrWhiteSpace(desc))
                    return desc.Trim();
            }
        }
        catch { }

        return culture?.NativeName ?? $"输入法 (0x{langId:X4})";
    }

    private static bool ActivateProfileSta(InputMethodProfile profile, nint targetHwnd)
    {
        nint validHwnd = ResolveValidTargetHwnd(targetHwnd);
        bool tsfOk = false;

        object? rawObj = null;
        try
        {
            if (TF_CreateInputProcessorProfiles(out rawObj) == 0 && rawObj is ITfInputProcessorProfileMgr mgr)
            {
                const uint flags = TF_IPPMF_FORSESSION | TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE;
                Guid clsid = profile.Clsid;
                Guid guidProfile = profile.GuidProfile;
                int hr = mgr.ActivateProfile(
                    profile.ProfileType,
                    profile.LangId,
                    in clsid,
                    in guidProfile,
                    profile.Hkl,
                    flags);
                tsfOk = hr == 0;
            }
        }
        catch { }
        finally
        {
            if (rawObj is not null)
            {
                try { Marshal.ReleaseComObject(rawObj); } catch { }
            }
        }

        // Post WM_INPUTLANGCHANGEREQUEST only for keyboard layouts (or explicit HKL when switching languages),
        // never overriding same-language TIP-to-TIP activation with a generic HKL.
        if (validHwnd != 0)
        {
            if (profile.ProfileType == TF_PROFILETYPE_KEYBOARDLAYOUT && profile.Hkl != 0)
            {
                PostMessageW(validHwnd, WM_INPUTLANGCHANGEREQUEST, 0, profile.Hkl);
            }
            RestoreFocusSafe(validHwnd);
        }

        return tsfOk || validHwnd != 0;
    }

    private static bool ReadChineseNativeMode(nint hwnd, bool fallback)
    {
        try
        {
            nint imeWnd = ImmGetDefaultIMEWnd(hwnd);
            if (imeWnd == 0) return fallback;

            if (SendMessageTimeoutW(imeWnd, Win32Constants.WM_IME_CONTROL, IMC_GETOPENSTATUS, 0, SMTO_ABORTIFHUNG, 60, out nint openPtr) != 0)
            {
                if (openPtr == 0) return false;
            }

            if (SendMessageTimeoutW(imeWnd, Win32Constants.WM_IME_CONTROL, IMC_GETCONVERSIONMODE, 0, SMTO_ABORTIFHUNG, 60, out nint convPtr) != 0)
            {
                return (convPtr.ToInt64() & IME_CMODE_NATIVE) != 0;
            }
        }
        catch { }
        return fallback;
    }

    private static nint ResolveValidTargetHwnd(nint preferredHwnd)
    {
        if (preferredHwnd != 0 && IsWindow(preferredHwnd))
            return preferredHwnd;

        nint fg = GetForegroundWindow();
        if (fg != 0 && IsWindow(fg))
            return fg;
        return 0;
    }

    private static void RestoreFocusSafe(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return;
        try
        {
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    internal static bool IsKeyboardTipCategory(Guid catid) => catid == GUID_TFCAT_TIP_KEYBOARD;

    internal static void EnforceSingleActiveProfile(List<InputMethodProfile> profiles)
    {
        bool seenActive = false;
        for (int i = 0; i < profiles.Count; i++)
        {
            if (profiles[i].IsActive)
            {
                if (!seenActive)
                {
                    seenActive = true;
                }
                else
                {
                    profiles[i] = profiles[i] with { IsActive = false };
                }
            }
        }
    }

    internal static string BuildProfileId(uint profileType, ushort langId, Guid clsid, Guid guidProfile, nint hkl)
    {
        return profileType == TF_PROFILETYPE_INPUTPROCESSOR
            ? $"tip:{langId:x4}:{clsid:N}:{guidProfile:N}"
            : $"kl:{langId:x4}:{hkl.ToInt64():x}";
    }

    internal static string ComputeShortBadge(string displayName, CultureInfo? culture, bool isChinese)
    {
        if (isChinese)
        {
            if (displayName.Contains("微信", StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains("WeType", StringComparison.OrdinalIgnoreCase))
                return "微";
            if (displayName.Contains("搜狗", StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains("Sogou", StringComparison.OrdinalIgnoreCase))
                return "搜";
            if (displayName.Contains("五笔", StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains("Wubi", StringComparison.OrdinalIgnoreCase))
                return "五";
            if (displayName.Contains("小狼毫", StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains("Rime", StringComparison.OrdinalIgnoreCase))
                return "R";
            if (displayName.Contains("拼音", StringComparison.OrdinalIgnoreCase) ||
                displayName.Contains("Pinyin", StringComparison.OrdinalIgnoreCase))
                return "拼";
            return "中";
        }

        string iso = culture?.TwoLetterISOLanguageName.ToLowerInvariant() ?? string.Empty;
        return iso switch
        {
            "en" => "EN",
            "ja" => "日",
            "ko" => "韩",
            _ when iso.Length >= 2 => iso[..2].ToUpperInvariant(),
            _ => "EN"
        };
    }

    private static string ResolveKeyboardLayoutDisplayName(nint hkl, CultureInfo? culture)
    {
        try
        {
            uint layoutId = (uint)((hkl.ToInt64() >> 16) & 0xFFFF);
            if (layoutId == 0) layoutId = (uint)(hkl.ToInt64() & 0xFFFF);
            string klid = layoutId.ToString("X8", CultureInfo.InvariantCulture);

            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts\{klid}");
            if (key is not null)
            {
                if (key.GetValue("Layout Display Name") is string indirect && !string.IsNullOrWhiteSpace(indirect))
                {
                    if (indirect.StartsWith('@'))
                    {
                        var sb = new StringBuilder(256);
                        if (SHLoadIndirectString(indirect, sb, sb.Capacity, 0) == 0 && sb.Length > 0)
                            return FormatKeyboardDisplay(culture, sb.ToString().Trim());
                    }
                    else
                    {
                        return FormatKeyboardDisplay(culture, indirect.Trim());
                    }
                }
                if (key.GetValue("Layout Text") is string layoutText && !string.IsNullOrWhiteSpace(layoutText))
                {
                    return FormatKeyboardDisplay(culture, layoutText.Trim());
                }
            }
        }
        catch { }

        if (culture is not null)
        {
            if (culture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase))
                return "英语 (美式键盘)";
            return culture.NativeName;
        }
        return "美式键盘";
    }

    private static string FormatKeyboardDisplay(CultureInfo? culture, string layoutName)
    {
        if (culture is null) return layoutName;
        string lang = culture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase)
            ? "英语"
            : culture.DisplayName.Split('(')[0].Trim();
        if (layoutName.Contains(lang, StringComparison.OrdinalIgnoreCase))
            return layoutName;
        return $"{lang} · {layoutName}";
    }

    private static CultureInfo? TryGetCulture(ushort langId)
    {
        if (langId == 0) return null;
        try { return CultureInfo.GetCultureInfo(langId); }
        catch { return null; }
    }

    private static bool IsChineseCulture(CultureInfo? culture, ushort langId)
    {
        if (culture is not null)
            return culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);
        return (langId & 0x03FF) == 0x0004; // LANG_CHINESE
    }

    private static T RunOnSta<T>(Func<T> func)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return func();

        T result = default!;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = func(); }
            catch (Exception ex) { captured = ex; }
        })
        {
            IsBackground = true,
            Name = "TaoView-TSF-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(1200);
        if (captured is not null) throw captured;
        return result;
    }
}
