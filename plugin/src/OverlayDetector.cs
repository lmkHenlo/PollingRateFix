using System;
using System.Reflection;
using BepInEx.Bootstrap;

namespace PollingRateFix
{
    /// <summary>
    /// Detects overlays that rely on Win32 legacy mouse messages or Unity IMGUI (Event.current)
    /// rather than Unity.InputSystem.Mouse—Steam Overlay, ReConfig, DevConsoleGui, and BepInEx
    /// ConfigurationManager—via cached optional reflection with zero hard assembly dependencies.
    /// </summary>
    internal sealed class OverlayDetector
    {
        private bool _initialized;
        private Func<bool> _isSteamOverlayActive;
        private Func<bool> _isDevConsoleActive;
        private Func<bool> _isReConfigOpen;
        private Func<bool> _isConfigManagerOpen;

        internal bool IsLegacyOverlayOpen(out string activeOverlay)
        {
            if (!_initialized)
                Initialize();

            if (_isSteamOverlayActive != null && SafeInvoke(_isSteamOverlayActive))
            {
                activeOverlay = "SteamOverlay";
                return true;
            }

            if (_isReConfigOpen != null && SafeInvoke(_isReConfigOpen))
            {
                activeOverlay = "ReConfig";
                return true;
            }

            if (_isDevConsoleActive != null && SafeInvoke(_isDevConsoleActive))
            {
                activeOverlay = "DevConsole";
                return true;
            }

            if (_isConfigManagerOpen != null && SafeInvoke(_isConfigManagerOpen))
            {
                activeOverlay = "ConfigurationManager";
                return true;
            }

            activeOverlay = null;
            return false;
        }

        private void Initialize()
        {
            _initialized = true;

            _isSteamOverlayActive = BindStaticBoolProperty("GameManager", "IsSteamOverlayActive");
            _isDevConsoleActive = BindStaticBoolProperty("DevConsoleGui", "Active");
            _isReConfigOpen = BindReConfigOpen();
            _isConfigManagerOpen = BindConfigManagerOpen();

            if (Plugin.LogStats != null && Plugin.LogStats.Value)
            {
                Plugin.Log?.LogInfo(
                    $"OverlayDetector hooks: SteamOverlay={_isSteamOverlayActive != null}, " +
                    $"ReConfig={_isReConfigOpen != null}, DevConsole={_isDevConsoleActive != null}, " +
                    $"ConfigManager={_isConfigManagerOpen != null}.");
            }
        }

        private static Func<bool> BindStaticBoolProperty(string typeName, string propertyName)
        {
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Type t = assemblies[i].GetType(typeName, throwOnError: false);
                    if (t == null)
                        continue;

                    PropertyInfo prop = t.GetProperty(propertyName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo getter = prop?.GetGetMethod(nonPublic: true);
                    if (getter != null && getter.ReturnType == typeof(bool) && getter.GetParameters().Length == 0)
                        return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getter);
                }
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"OverlayDetector could not bind {typeName}.{propertyName}: {e.Message}");
            }
            return null;
        }

        private static Func<bool> BindReConfigOpen()
        {
            try
            {
                if (!Chainloader.PluginInfos.TryGetValue("com.reconfig", out var info) || info?.Instance == null)
                    return null;

                object pluginInstance = info.Instance;
                FieldInfo hostField = pluginInstance.GetType().GetField("_host", BindingFlags.NonPublic | BindingFlags.Instance);
                object host = hostField?.GetValue(pluginInstance);
                if (host == null)
                    return null;

                PropertyInfo isOpenProp = host.GetType().GetProperty("IsOpen", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo getter = isOpenProp?.GetGetMethod(nonPublic: false);
                if (getter != null && getter.ReturnType == typeof(bool) && getter.GetParameters().Length == 0)
                    return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), host, getter);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"OverlayDetector could not bind ReConfig overlay state: {e.Message}");
            }
            return null;
        }

        private static Func<bool> BindConfigManagerOpen()
        {
            try
            {
                if (!Chainloader.PluginInfos.TryGetValue("com.bepis.bepinex.configurationmanager", out var info) || info?.Instance == null)
                    return null;

                object instance = info.Instance;
                PropertyInfo prop = instance.GetType().GetProperty("DisplayingWindow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo getter = prop?.GetGetMethod(nonPublic: true);
                if (getter != null && getter.ReturnType == typeof(bool) && getter.GetParameters().Length == 0)
                    return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), instance, getter);
            }
            catch (Exception e)
            {
                Plugin.Log?.LogWarning($"OverlayDetector could not bind ConfigurationManager state: {e.Message}");
            }
            return null;
        }

        private static bool SafeInvoke(Func<bool> check)
        {
            try { return check(); }
            catch { return false; }
        }
    }
}
