#if PIE_UNITY_SPLIT_SOURCES
using UnityEditor;
using UnityEngine;

namespace Pie.Editor
{
    [InitializeOnLoad]
    internal static class PieDevRpcEditorBootstrap
    {
        private static bool _registeredUpdate;
        private static bool _wasPlaying;
        [System.Serializable]
        private class ThreadInfoPayload
        {
            public int mainThreadId;
            public int currentThreadId;
        }

        static PieDevRpcEditorBootstrap()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;
            if (!_registeredUpdate)
            {
                EditorApplication.update += Tick;
                _registeredUpdate = true;
            }
            EditorApplication.delayCall += PieDevRpcDispatcher.InitializeMainThread;
            AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;
            EditorApplication.playModeStateChanged -= HandlePlayModeStateChanged;
            EditorApplication.playModeStateChanged += HandlePlayModeStateChanged;
            PieDevRpcServer.Start();
            PieHostBridge.Register("pie.dev_rpc", PieDevRpc.InvokeHostCall);
            PieHostBridge.Register("pie.host_bridge", PieHostBridge.InvokeHostBridge);
            PieUnityCapabilitiesBootstrap.InitializeEditor();
            PieGameViewMovie.RegisterCapability();
            PieDevRpc.Register("rpc.thread_info", _ => JsonUtility.ToJson(new ThreadInfoPayload
            {
                mainThreadId = PieDevRpcDispatcher.MainThreadId,
                currentThreadId = PieDevRpcDispatcher.CurrentThreadId,
            }));

            PieChatWindow.EnsureDevRpcReady();
        }

        private static void HandleBeforeAssemblyReload()
        {
            PieDevRpcServer.BeginDomainReloadShutdown();
        }

        private static void HandlePlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode || state == PlayModeStateChange.EnteredEditMode)
            {
                PieBridge.Instance?.NotifyPlayModeChanged();
            }
        }

        private static void Tick()
        {
            PieDevRpcDispatcher.Tick();
            var playing = EditorApplication.isPlayingOrWillChangePlaymode;
            if (_wasPlaying && !playing)
            {
                PieUnityCapabilitiesBootstrap.InitializeEditor();
                PieGameViewMovie.RegisterCapability();
                PieChatWindow.EnsureDevRpcReady();
                PieChatWindow.DevRpcReconnectIfOpen();
            }
            _wasPlaying = playing;
            PieUnityCapabilitiesBootstrap.HeartbeatEditor();
        }
    }
}

#endif
