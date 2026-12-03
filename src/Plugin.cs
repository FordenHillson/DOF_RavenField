using BepInEx;
using UnityEngine;

namespace MWDoF
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.fordg.mwdof";
        public const string PluginName = "MW2019 Depth of Field";
        public const string PluginVersion = "2.1.1";

        private MWDofConfig _config;
        private GameObject _hostGo;

        private void Awake()
        {
            _config = new MWDofConfig(Config);

            _hostGo = new GameObject("MWDoF_RuntimeHost");
            DontDestroyOnLoad(_hostGo);
            _hostGo.hideFlags = HideFlags.HideAndDontSave;

            var controller = _hostGo.AddComponent<MWDofController>();
            var menuUi = _hostGo.AddComponent<MWDofMenuUi>();

            controller.Initialize(_config, Logger, menuUi);
            menuUi.Initialize(_config, controller);

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded! UI: {_config.MenuHotkey.Value} | Quick Toggle: {_config.ToggleModifier.Value}+{_config.MenuHotkey.Value} | Preset: {_config.ActivePreset.Value} | Quality: {_config.Quality.Value}");
        }

        private void OnDestroy()
        {
            if (_hostGo != null)
            {
                Destroy(_hostGo);
                _hostGo = null;
            }
        }
    }
}
