using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PollingRateFix
{
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.lmkhenlo.pollingratefix";
        public const string Name = "PollingRateFix";
        public const string Version = "0.1.0";

        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> FixUnlockedMenus;
        internal static ConfigEntry<Key> ToggleKey;
        internal static ConfigEntry<Key> UnlockedMenuToggleKey;
        internal static ConfigEntry<bool> LogStats;

        private MouseBridge _bridge;
        private EventHandler _processExitHandler;

        private void Awake()
        {
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "Offload high-polling-rate mouse Raw Input to a dedicated background GetRawInputBuffer thread.");
            FixUnlockedMenus = Config.Bind("General", "FixUnlockedMenus", true,
                "Also apply RIDEV_NOLEGACY Raw Input offloading in unlocked menus (auto-yields for Steam Overlay, ReConfig, DevConsole, and window borders).");
            ToggleKey = Config.Bind("General", "ToggleKey", Key.None,
                "Optional hotkey to toggle PollingRateFix on/off in-game (synced with config; None disables the hotkey).");
            UnlockedMenuToggleKey = Config.Bind("General", "UnlockedMenuToggleKey", Key.None,
                "Optional hotkey to toggle FixUnlockedMenus on/off in-game (synced with config; None disables the hotkey).");
            LogStats = Config.Bind("Debug", "LogStats", false,
                "Log mode transitions and periodic raw packet drain / batch coalescing statistics.");

            if (Application.platform != RuntimePlatform.WindowsPlayer &&
                Application.platform != RuntimePlatform.WindowsEditor)
            {
                Log.LogWarning($"{Name} only runs on Windows; staying inactive.");
                return;
            }

            try
            {
                var thread = new RawMouseThread();
                if (!thread.Start())
                {
                    Log.LogError($"{Name} failed to start background RawInput thread: {thread.StartupError}");
                    return;
                }

                var host = new GameObject("PollingRateFixHost");
                DontDestroyOnLoad(host);
                host.hideFlags = HideFlags.HideAndDontSave;
                _bridge = host.AddComponent<MouseBridge>();
                _bridge.Initialize(thread, Enabled.Value, FixUnlockedMenus.Value);

                Enabled.SettingChanged += OnEnabledSettingChanged;
                FixUnlockedMenus.SettingChanged += OnFixUnlockedMenusSettingChanged;

                _processExitHandler = OnProcessExit;
                AppDomain.CurrentDomain.ProcessExit += _processExitHandler;

                Log.LogInfo(
                    $"{Name} {Version} loaded (Enabled={Enabled.Value}, FixUnlockedMenus={FixUnlockedMenus.Value}, " +
                    $"ToggleKey={ToggleKey.Value}, MenuToggleKey={UnlockedMenuToggleKey.Value}, bgHwnd=0x{thread.Hwnd.ToInt64():X}).");
            }
            catch (Exception e)
            {
                Log.LogError($"{Name} failed during Awake: {e}");
            }
        }

        private void OnEnabledSettingChanged(object sender, EventArgs e)
        {
            _bridge?.SetActive(Enabled.Value);
        }

        private void OnFixUnlockedMenusSettingChanged(object sender, EventArgs e)
        {
            _bridge?.SetFixUnlockedMenus(FixUnlockedMenus.Value);
        }

        private void OnProcessExit(object sender, EventArgs e)
        {
            _bridge?.ShutdownFromProcessExit();
        }

        private void OnDestroy()
        {
            if (Enabled != null)
                Enabled.SettingChanged -= OnEnabledSettingChanged;
            if (FixUnlockedMenus != null)
                FixUnlockedMenus.SettingChanged -= OnFixUnlockedMenusSettingChanged;
            if (_processExitHandler != null)
            {
                AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
                _processExitHandler = null;
            }

            _bridge?.Shutdown();
        }
    }
}
