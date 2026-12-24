using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;
#endif

namespace Pie
{
    [Serializable]
    public sealed class PieTestFailureEntry
    {
        public string FullName = "";
        public string Message = "";
        public string StackTrace = "";
        public double DurationMs;
    }

    [Serializable]
    public sealed class PieTestRunSnapshot
    {
        public string RunId = "";
        public string Mode = "edit";
        public string Status = "idle";
        public string Error = "";
        public string ExecutionGuid = "";
        public int TotalCount;
        public int PassedCount;
        public int FailedCount;
        public int SuiteFailureCount;
        public int SkippedCount;
        public int InconclusiveCount;
        public double DurationMs;
        public bool FailuresTruncated;
        public List<PieTestFailureEntry> Failures = new List<PieTestFailureEntry>();
    }

    /// <summary>
    /// Pure-logic bounded test run tracker (offline testable via dotnet, and used
    /// by the Editor TestRunnerApi bridge with SessionState reload persistence).
    /// </summary>
    public sealed class PieTestRunTracker
    {
        public const int MaxFailures = 32;
        public const int MaxMessageChars = 400;
        public const int MaxStackChars = 800;

        private readonly Dictionary<string, PieTestRunSnapshot> _runs = new Dictionary<string, PieTestRunSnapshot>(StringComparer.Ordinal);
        private readonly List<string> _order = new List<string>();
        private string _latestRunId = "";

        public string LatestRunId => _latestRunId;

        public bool HasActiveRun
        {
            get
            {
                foreach (var kv in _runs)
                {
                    if (string.Equals(kv.Value.Status, "running", StringComparison.Ordinal))
                        return true;
                }
                return false;
            }
        }

        public PieTestRunSnapshot GetActiveRun()
        {
            for (int i = _order.Count - 1; i >= 0; i--)
            {
                if (_runs.TryGetValue(_order[i], out var snap) && string.Equals(snap.Status, "running", StringComparison.Ordinal))
                    return snap;
            }
            return null;
        }

        public void RestoreSnapshot(PieTestRunSnapshot snap)
        {
            if (snap == null || string.IsNullOrWhiteSpace(snap.RunId)) return;
            if (snap.Failures == null) snap.Failures = new List<PieTestFailureEntry>();
            _runs[snap.RunId] = snap;
            if (!_order.Contains(snap.RunId)) _order.Add(snap.RunId);
            _latestRunId = snap.RunId;
        }

        public PieTestRunSnapshot BeginRun(string mode)
        {
            string runId = "utr-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var snap = new PieTestRunSnapshot
            {
                RunId = runId,
                Mode = string.Equals(mode, "play", StringComparison.OrdinalIgnoreCase) ? "play" : "edit",
                Status = "running",
            };
            _runs[runId] = snap;
            _order.Add(runId);
            _latestRunId = runId;
            while (_order.Count > 16)
            {
                string old = _order[0];
                _order.RemoveAt(0);
                _runs.Remove(old);
            }
            return snap;
        }

        public void RecordLeafResult(string runId, string fullName, string status, string message, string stackTrace, double durationSeconds)
        {
            if (!_runs.TryGetValue(runId, out var snap)) return;
            if (!string.Equals(snap.Status, "running", StringComparison.Ordinal)) return;
            snap.TotalCount++;
            double ms = Math.Max(0.0, durationSeconds * 1000.0);
            snap.DurationMs += ms;
            string norm = (status ?? "").Trim().ToLowerInvariant();
            if (norm == "passed")
            {
                snap.PassedCount++;
            }
            else if (norm == "skipped")
            {
                snap.SkippedCount++;
            }
            else if (norm == "inconclusive")
            {
                snap.InconclusiveCount++;
            }
            else
            {
                snap.FailedCount++;
                AddFailureEntry(snap, fullName, message, stackTrace, ms);
            }
        }

        public void RecordSuiteFailure(string runId, string fullName, string message, string stackTrace, double durationSeconds = 0.0)
        {
            if (!_runs.TryGetValue(runId, out var snap)) return;
            if (!string.Equals(snap.Status, "running", StringComparison.Ordinal)) return;
            snap.SuiteFailureCount++;
            AddFailureEntry(snap, fullName, string.IsNullOrEmpty(message) ? "Suite/fixture setup or teardown failed" : message, stackTrace, Math.Max(0.0, durationSeconds * 1000.0));
        }

        private static void AddFailureEntry(PieTestRunSnapshot snap, string fullName, string message, string stackTrace, double ms)
        {
            if (snap.Failures.Count < MaxFailures)
            {
                snap.Failures.Add(new PieTestFailureEntry
                {
                    FullName = Truncate(fullName, 240),
                    Message = Truncate(message, MaxMessageChars),
                    StackTrace = Truncate(stackTrace, MaxStackChars),
                    DurationMs = Math.Round(ms, 2),
                });
            }
            else
            {
                snap.FailuresTruncated = true;
            }
        }

        public void FinishRun(string runId, string error = "", string rootStatus = "", string rootMessage = "", string rootStack = "")
        {
            if (!_runs.TryGetValue(runId, out var snap)) return;
            if (!string.Equals(snap.Status, "running", StringComparison.Ordinal)) return;
            if (!string.IsNullOrEmpty(error))
            {
                snap.Status = "error";
                snap.Error = Truncate(error, MaxMessageChars);
                return;
            }
            string normRoot = (rootStatus ?? "").Trim().ToLowerInvariant();
            if (normRoot == "failed" && snap.FailedCount == 0 && snap.SuiteFailureCount == 0)
            {
                snap.SuiteFailureCount++;
                AddFailureEntry(snap, "(TestRun)", string.IsNullOrEmpty(rootMessage) ? "Run finished with Failed status" : rootMessage, rootStack, 0.0);
            }
            if (snap.FailedCount > 0 || snap.SuiteFailureCount > 0 || normRoot == "failed")
                snap.Status = "failed";
            else if (snap.PassedCount == 0 && snap.SkippedCount > 0 && snap.InconclusiveCount == 0)
                snap.Status = "skipped";
            else if (snap.TotalCount == 0 || snap.InconclusiveCount > 0 || normRoot == "inconclusive")
                snap.Status = "inconclusive";
            else
                snap.Status = "passed";
        }

        public PieTestRunSnapshot GetRun(string runId)
        {
            string key = string.IsNullOrWhiteSpace(runId) ? _latestRunId : runId.Trim();
            if (string.IsNullOrEmpty(key)) return null;
            return _runs.TryGetValue(key, out var snap) ? snap : null;
        }

        public static string FormatSnapshotJson(PieTestRunSnapshot snap)
        {
            if (snap == null)
                return "{\"ok\":false,\"status\":\"not_found\",\"error\":\"TEST_RUN_NOT_FOUND\"}";
            var sb = new StringBuilder(512);
            sb.Append("{\"ok\":true,\"runId\":\"").Append(Escape(snap.RunId))
                .Append("\",\"mode\":\"").Append(Escape(snap.Mode))
                .Append("\",\"status\":\"").Append(Escape(snap.Status)).Append('"');
            if (!string.IsNullOrEmpty(snap.Error))
                sb.Append(",\"error\":\"").Append(Escape(snap.Error)).Append('"');
            sb.Append(",\"totalCount\":").Append(snap.TotalCount)
                .Append(",\"passedCount\":").Append(snap.PassedCount)
                .Append(",\"failedCount\":").Append(snap.FailedCount)
                .Append(",\"skippedCount\":").Append(snap.SkippedCount)
                .Append(",\"inconclusiveCount\":").Append(snap.InconclusiveCount)
                .Append(",\"durationMs\":").Append(Math.Round(snap.DurationMs, 2).ToString("0.##", CultureInfo.InvariantCulture))
                .Append(",\"failuresTruncated\":").Append(snap.FailuresTruncated ? "true" : "false")
                .Append(",\"failures\":[");
            for (int i = 0; i < snap.Failures.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var f = snap.Failures[i];
                sb.Append("{\"fullName\":\"").Append(Escape(f.FullName))
                    .Append("\",\"message\":\"").Append(Escape(f.Message))
                    .Append("\",\"stackTrace\":\"").Append(Escape(f.StackTrace))
                    .Append("\",\"durationMs\":").Append(f.DurationMs.ToString("0.##", CultureInfo.InvariantCulture))
                    .Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, Math.Max(0, max - 1)) + "…";
        }

        internal static string EscapeJson(string value) => Escape(value);

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Editor-only Unity Test Runner RPC bridge (unity_test_run / unity_test_status).
    /// Resolves UnityEditor.TestTools.TestRunner.Api via reflection + DispatchProxy so
    /// Pie.Runtime/Pie.Editor require zero hard dependency on com.unity.test-framework.
    /// </summary>
    public static class PieUnityTestRunner
    {
        private const string SessionStateKey = "Pie.UnityTestRunner.LatestRunSnapshot";
        private const string LastExecutionGuidKey = "Pie.UnityTestRunner.LastExecutionGuid";
        private static readonly PieTestRunTracker Tracker = new PieTestRunTracker();
#if UNITY_EDITOR
        private static TestCallbacksDispatchProxy _activeProxy;
        private static string _lastNativeExecutionGuid = "";
        private static bool _pendingReloadReconciliation;

        internal static void PersistSnapshot(PieTestRunSnapshot snap)
        {
            if (snap == null) return;
            try { SessionState.SetString(SessionStateKey, JsonUtility.ToJson(snap)); }
            catch { /* ignore persistence errors */ }
        }

        private static void PersistLastExecutionGuid(string guid)
        {
            _lastNativeExecutionGuid = guid ?? "";
            try { SessionState.SetString(LastExecutionGuidKey, _lastNativeExecutionGuid); }
            catch { /* ignore persistence errors */ }
        }

        private static bool? QueryNativeRunIsActive(Type apiType, string executionGuid)
        {
            if (apiType == null || string.IsNullOrWhiteSpace(executionGuid)) return null;
            try
            {
                var isRunningMethod = apiType.GetMethod(
                    "IsRunning",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(string) },
                    null);
                if (isRunningMethod == null) return null;
                object res = isRunningMethod.Invoke(null, new object[] { executionGuid });
                return res is bool b ? b : (bool?)null;
            }
            catch
            {
                return null;
            }
        }

        private static bool? QueryNativeAnyRunActive(Type apiType)
        {
            if (apiType == null) return null;
            try
            {
                var isActiveMethod = apiType.GetMethod(
                    "IsRunActive",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null);
                if (isActiveMethod == null) return null;
                object res = isActiveMethod.Invoke(null, null);
                return res is bool b ? b : (bool?)null;
            }
            catch
            {
                return null;
            }
        }

        private static void ReconcileActiveRunWithFramework()
        {
            if (_pendingReloadReconciliation) return;
            var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
            var active = Tracker.GetActiveRun();
            if (active != null)
            {
                bool? stillRunning = !string.IsNullOrWhiteSpace(active.ExecutionGuid)
                    ? QueryNativeRunIsActive(apiType, active.ExecutionGuid)
                    : QueryNativeAnyRunActive(apiType);
                if (stillRunning == false)
                {
                    Tracker.FinishRun(active.RunId, "TEST_RUN_CANCELED_OR_GONE: native test job is no longer running");
                    PersistSnapshot(active);
                    var proxy = _activeProxy;
                    _activeProxy = null;
                    proxy?.Cleanup();
                }
            }
            if (!string.IsNullOrWhiteSpace(_lastNativeExecutionGuid))
            {
                bool? lastStillRunning = QueryNativeRunIsActive(apiType, _lastNativeExecutionGuid);
                if (lastStillRunning == false)
                {
                    PersistLastExecutionGuid("");
                }
            }
        }

        private static void CompleteReloadReconciliation()
        {
            _pendingReloadReconciliation = false;
            ReconcileActiveRunWithFramework();
        }

        [InitializeOnLoadMethod]
        private static void RestoreAfterDomainReload()
        {
            ScriptableObject apiObj = null;
            try
            {
                _lastNativeExecutionGuid = SessionState.GetString(LastExecutionGuidKey, "") ?? "";
                string raw = SessionState.GetString(SessionStateKey, "");
                if (string.IsNullOrWhiteSpace(raw)) return;
                var restored = JsonUtility.FromJson<PieTestRunSnapshot>(raw);
                if (restored == null || string.IsNullOrWhiteSpace(restored.RunId)) return;
                Tracker.RestoreSnapshot(restored);
                if (!string.IsNullOrWhiteSpace(restored.ExecutionGuid) && string.IsNullOrWhiteSpace(_lastNativeExecutionGuid))
                    _lastNativeExecutionGuid = restored.ExecutionGuid;
                if (!string.Equals(restored.Status, "running", StringComparison.Ordinal)) return;

                var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                var callbacksType = FindType("UnityEditor.TestTools.TestRunner.Api.ICallbacks");
                if (apiType == null || callbacksType == null) return;

                // Re-attach callbacks immediately BEFORE UTF's ResumeRunningJobs fires, and defer
                // authoritative IsRunning reconciliation to delayCall so InitializeOnLoadMethod
                // ordering cannot cancel a healthy native run before UTF restores its runner table.
                var errorCallbacksType = FindType("UnityEditor.TestTools.TestRunner.Api.IErrorCallbacks");
                apiObj = ScriptableObject.CreateInstance(apiType);
                _activeProxy = RegisterSingleRunCallback(restored.RunId, apiObj, apiType, callbacksType, errorCallbacksType);
                _pendingReloadReconciliation = true;
                EditorApplication.delayCall += CompleteReloadReconciliation;
            }
            catch
            {
                if (_activeProxy == null && apiObj != null)
                {
                    try { UnityEngine.Object.DestroyImmediate(apiObj); } catch { }
                }
                // Best-effort domain-reload recovery.
            }
        }
#endif

        [Serializable]
        private sealed class RunPayload
        {
            public string mode = "edit";
            public string[] testNames;
            public string[] groupNames;
            public string[] categoryNames;
            public string[] assemblyNames;
            public bool saveDirtyScenes;
        }

        [Serializable]
        private sealed class StatusPayload
        {
            public string runId = "";
        }

        public static void RegisterEditorTools()
        {
#if UNITY_EDITOR
            PieUnityCapabilityRegistry.RegisterTool(
                "unity_test_run",
                "unity.test",
                "Start Unity Test Runner (EditMode or PlayMode) tests asynchronously and return runId.",
                "editor",
                false,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "mode", type = "string", required = false },
                    new PieUnityParameterDescriptor { name = "testNames", type = "array", required = false },
                    new PieUnityParameterDescriptor { name = "groupNames", type = "array", required = false },
                    new PieUnityParameterDescriptor { name = "categoryNames", type = "array", required = false },
                    new PieUnityParameterDescriptor { name = "assemblyNames", type = "array", required = false },
                    new PieUnityParameterDescriptor { name = "saveDirtyScenes", type = "boolean", required = false },
                },
                StartTestRunJson,
                capabilityKind: "host",
                writeScope: "editor",
                canTriggerDomainReload: true);

            PieUnityCapabilityRegistry.RegisterTool(
                "unity_test_status",
                "unity.test",
                "Poll status and structured failure stacks of a unity_test_run execution.",
                "editor",
                true,
                false,
                null,
                new[]
                {
                    new PieUnityParameterDescriptor { name = "runId", type = "string", required = false },
                },
                GetTestStatusJson,
                capabilityKind: "inspect",
                writeScope: "none");
#endif
        }

        public static string GetTestStatusJson(string argsJson)
        {
#if UNITY_EDITOR
            ReconcileActiveRunWithFramework();
#endif
            var payload = string.IsNullOrWhiteSpace(argsJson)
                ? new StatusPayload()
                : (JsonUtility.FromJson<StatusPayload>(argsJson) ?? new StatusPayload());
            return PieTestRunTracker.FormatSnapshotJson(Tracker.GetRun(payload.runId));
        }

        public static string StartTestRunJson(string argsJson)
        {
#if UNITY_EDITOR
            var payload = string.IsNullOrWhiteSpace(argsJson)
                ? new RunPayload()
                : (JsonUtility.FromJson<RunPayload>(argsJson) ?? new RunPayload());
            string mode = string.Equals(payload.mode, "play", StringComparison.OrdinalIgnoreCase) ? "play" : "edit";

            // Perform ALL admission checks BEFORE any scene-saving side effects.
            if (_pendingReloadReconciliation)
            {
                return "{\"ok\":false,\"status\":\"busy\",\"error\":\"TEST_RUN_RECOVERY_PENDING: waiting for Unity Test Framework reload reconciliation\"}";
            }

            ReconcileActiveRunWithFramework();
            if (Tracker.HasActiveRun)
            {
                var active = Tracker.GetActiveRun();
                return "{\"ok\":false,\"status\":\"busy\",\"error\":\"TEST_RUN_ALREADY_IN_PROGRESS: active runId="
                    + PieTestRunTracker.EscapeJson(active?.RunId ?? "") + "\"}";
            }

            var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
            var execSettingsType = FindType("UnityEditor.TestTools.TestRunner.Api.ExecutionSettings");
            var filterType = FindType("UnityEditor.TestTools.TestRunner.Api.Filter");
            var testModeType = FindType("UnityEditor.TestTools.TestRunner.Api.TestMode");
            var callbacksType = FindType("UnityEditor.TestTools.TestRunner.Api.ICallbacks");
            var errorCallbacksType = FindType("UnityEditor.TestTools.TestRunner.Api.IErrorCallbacks");
            if (apiType == null || execSettingsType == null || filterType == null || testModeType == null || callbacksType == null)
            {
                return "{\"ok\":false,\"status\":\"unavailable\",\"error\":\"TEST_FRAMEWORK_UNAVAILABLE: com.unity.test-framework is not installed\"}";
            }

            if (!string.IsNullOrWhiteSpace(_lastNativeExecutionGuid)
                && QueryNativeRunIsActive(apiType, _lastNativeExecutionGuid) == true)
            {
                return "{\"ok\":false,\"status\":\"busy\",\"error\":\"TEST_RUN_CLEANUP_IN_PROGRESS: previous native test job is still finalizing\"}";
            }
            if (QueryNativeAnyRunActive(apiType) == true)
            {
                return "{\"ok\":false,\"status\":\"busy\",\"error\":\"NATIVE_TEST_RUN_ACTIVE: another Unity Test Runner job is currently active\"}";
            }

            var dirtyScenes = new List<string>();
            int sceneCount = SceneManager.sceneCount;
            for (int i = 0; i < sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                if (s.isLoaded && s.isDirty)
                    dirtyScenes.Add(string.IsNullOrEmpty(s.path) ? s.name : s.path);
            }
            if (dirtyScenes.Count > 0)
            {
                if (payload.saveDirtyScenes)
                {
                    if (!EditorSceneManager.SaveOpenScenes())
                        return "{\"ok\":false,\"status\":\"blocked\",\"error\":\"SAVE_SCENES_FAILED: failed to save dirty scenes before unity_test_run\"}";
                }
                else
                {
                    return "{\"ok\":false,\"status\":\"blocked\",\"error\":\"DIRTY_SCENES: save or revert modified scenes before unity_test_run (or pass saveDirtyScenes:true) to avoid blocking Save modal: "
                        + PieTestRunTracker.EscapeJson(string.Join(", ", dirtyScenes)) + "\"}";
                }
            }

            var snap = Tracker.BeginRun(mode);
            PersistSnapshot(snap);
            ScriptableObject apiObj = null;
            TestCallbacksDispatchProxy dispatch = null;
            try
            {
                apiObj = ScriptableObject.CreateInstance(apiType);
                var filter = Activator.CreateInstance(filterType);
                object modeVal = Enum.Parse(testModeType, mode == "play" ? "PlayMode" : "EditMode", true);
                SetMember(filterType, filter, "testMode", modeVal);
                if (payload.testNames != null && payload.testNames.Length > 0) SetMember(filterType, filter, "testNames", payload.testNames);
                if (payload.groupNames != null && payload.groupNames.Length > 0) SetMember(filterType, filter, "groupNames", payload.groupNames);
                if (payload.categoryNames != null && payload.categoryNames.Length > 0) SetMember(filterType, filter, "categoryNames", payload.categoryNames);
                if (payload.assemblyNames != null && payload.assemblyNames.Length > 0) SetMember(filterType, filter, "assemblyNames", payload.assemblyNames);

                var filterArr = Array.CreateInstance(filterType, 1);
                filterArr.SetValue(filter, 0);
                var settings = Activator.CreateInstance(execSettingsType, new object[] { filterArr });

                // Register ONE proxy only: IErrorCallbacks inherits ICallbacks, so registering
                // both would duplicate every TestFinished/RunFinished callback.
                dispatch = RegisterSingleRunCallback(snap.RunId, apiObj, apiType, callbacksType, errorCallbacksType);
                _activeProxy = dispatch;

                var executeMethod = apiType.GetMethod("Execute", new[] { execSettingsType });
                if (executeMethod == null)
                    throw new MissingMethodException(apiType.FullName, "Execute");
                object execResult = executeMethod.Invoke(apiObj, new object[] { settings });
                if (execResult is string guid && !string.IsNullOrEmpty(guid))
                {
                    snap.ExecutionGuid = guid;
                    PersistLastExecutionGuid(guid);
                    PersistSnapshot(snap);
                }
                return PieTestRunTracker.FormatSnapshotJson(snap);
            }
            catch (Exception ex)
            {
                var root = ex.InnerException ?? ex;
                Tracker.FinishRun(snap.RunId, root.GetType().Name + ": " + root.Message);
                PersistSnapshot(snap);
                if (ReferenceEquals(_activeProxy, dispatch)) _activeProxy = null;
                dispatch?.Cleanup();
                if (apiObj != null) UnityEngine.Object.DestroyImmediate(apiObj);
                return PieTestRunTracker.FormatSnapshotJson(snap);
            }
#else
            return "{\"ok\":false,\"status\":\"unavailable\",\"error\":\"unity_test_run is only available in the Unity Editor\"}";
#endif
        }

#if UNITY_EDITOR
        private static Type FindType(string fullName)
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                var t = assemblies[i].GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }

        private static MethodInfo FindCallbacksMethod(Type apiType, string name, Type callbacksType)
        {
            var methods = apiType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            MethodInfo fallback = null;
            for (int i = 0; i < methods.Length; i++)
            {
                var m = methods[i];
                if (m.Name != name) continue;
                var ps = m.GetParameters();
                if (m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1)
                {
                    if (ps.Length == 2 && ps[1].ParameterType == typeof(int))
                        return m.MakeGenericMethod(callbacksType);
                    if (ps.Length == 1)
                        fallback = m.MakeGenericMethod(callbacksType);
                }
                else if (!m.IsGenericMethod)
                {
                    if (ps.Length == 2 && ps[0].ParameterType.IsAssignableFrom(callbacksType) && ps[1].ParameterType == typeof(int))
                        return m;
                    if (ps.Length == 1 && ps[0].ParameterType.IsAssignableFrom(callbacksType))
                        fallback = m;
                }
            }
            return fallback;
        }

        private static void SetMember(Type type, object target, string name, object value)
        {
            var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (field != null) { field.SetValue(target, value); return; }
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.CanWrite) prop.SetValue(target, value);
        }

        private static TestCallbacksDispatchProxy RegisterSingleRunCallback(
            string runId,
            ScriptableObject apiObj,
            Type apiType,
            Type callbacksType,
            Type errorCallbacksType)
        {
            Type targetInterface = (errorCallbacksType != null && callbacksType.IsAssignableFrom(errorCallbacksType))
                ? errorCallbacksType
                : callbacksType;
            var createMethod = typeof(DispatchProxy).GetMethod("Create", BindingFlags.Public | BindingFlags.Static);
            object proxy = createMethod.MakeGenericMethod(targetInterface, typeof(TestCallbacksDispatchProxy)).Invoke(null, null);
            var dispatch = (TestCallbacksDispatchProxy)proxy;
            dispatch.Initialize(runId, Tracker, apiObj, apiType, targetInterface, proxy);

            var registerMethod = FindCallbacksMethod(apiType, "RegisterCallbacks", targetInterface);
            if (registerMethod == null)
                throw new MissingMethodException(apiType.FullName, "RegisterCallbacks");
            if (registerMethod.GetParameters().Length == 2)
                registerMethod.Invoke(apiObj, new object[] { proxy, 0 });
            else
                registerMethod.Invoke(apiObj, new object[] { proxy });
            return dispatch;
        }

        public class TestCallbacksDispatchProxy : DispatchProxy
        {
            private string _runId;
            private PieTestRunTracker _tracker;
            private ScriptableObject _apiObj;
            private Type _apiType;
            private Type _callbacksType;
            private object _proxySelf;
            private bool _cleanedUp;

            internal void Initialize(
                string runId,
                PieTestRunTracker tracker,
                ScriptableObject apiObj,
                Type apiType,
                Type callbacksType,
                object proxySelf)
            {
                _runId = runId;
                _tracker = tracker;
                _apiObj = apiObj;
                _apiType = apiType;
                _callbacksType = callbacksType;
                _proxySelf = proxySelf;
            }

            internal void Cleanup()
            {
                if (_cleanedUp) return;
                _cleanedUp = true;
                if (ReferenceEquals(_activeProxy, this)) _activeProxy = null;
                try
                {
                    var unreg = _apiType != null && _callbacksType != null && _apiObj != null
                        ? FindCallbacksMethod(_apiType, "UnregisterCallbacks", _callbacksType)
                        : null;
                    unreg?.Invoke(_apiObj, new[] { _proxySelf });
                }
                catch { }
                if (_apiObj != null)
                {
                    try { UnityEngine.Object.DestroyImmediate(_apiObj); } catch { }
                    _apiObj = null;
                }
            }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod == null) return null;
                string name = targetMethod.Name;
                if (name == "Equals" && args != null && args.Length == 1) return ReferenceEquals(_proxySelf, args[0]);
                if (name == "GetHashCode") return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_proxySelf ?? this);
                if (name == "ToString") return "PieTestCallbacksProxy(" + (_runId ?? "") + ")";
                if (_tracker == null || _cleanedUp) return null;
                if (name == "TestFinished" && args != null && args.Length > 0 && args[0] != null)
                {
                    object result = args[0];
                    var t = result.GetType();
                    bool hasChildren = GetProp<bool>(t, result, "HasChildren");
                    string fullName = GetProp<string>(t, result, "FullName") ?? GetProp<string>(t, result, "Name") ?? "";
                    object statusObj = t.GetProperty("TestStatus")?.GetValue(result);
                    string statusStr = statusObj != null ? statusObj.ToString() : "Failed";
                    string message = GetProp<string>(t, result, "Message") ?? "";
                    string stack = GetProp<string>(t, result, "StackTrace") ?? "";
                    double duration = GetProp<double>(t, result, "Duration");
                    if (!hasChildren)
                    {
                        _tracker.RecordLeafResult(_runId, fullName, statusStr, message, stack, duration);
                    }
                    else if (string.Equals(statusStr, "Failed", StringComparison.OrdinalIgnoreCase)
                             && (!string.IsNullOrEmpty(message) || !string.IsNullOrEmpty(stack)))
                    {
                        _tracker.RecordSuiteFailure(_runId, fullName, message, stack, duration);
                    }
                    PersistSnapshot(_tracker.GetRun(_runId));
                }
                else if (name == "OnError")
                {
                    string errMsg = args != null && args.Length > 0 && args[0] != null ? args[0].ToString() : "TestRunnerApi error";
                    _tracker.FinishRun(_runId, errMsg);
                    PersistSnapshot(_tracker.GetRun(_runId));
                    Cleanup();
                }
                else if (name == "RunFinished")
                {
                    string rootStatus = "";
                    string rootMessage = "";
                    string rootStack = "";
                    if (args != null && args.Length > 0 && args[0] != null)
                    {
                        var rt = args[0].GetType();
                        object st = rt.GetProperty("TestStatus")?.GetValue(args[0]);
                        rootStatus = st != null ? st.ToString() : "";
                        rootMessage = GetProp<string>(rt, args[0], "Message") ?? "";
                        rootStack = GetProp<string>(rt, args[0], "StackTrace") ?? "";
                    }
                    _tracker.FinishRun(_runId, "", rootStatus, rootMessage, rootStack);
                    PersistSnapshot(_tracker.GetRun(_runId));
                    Cleanup();
                }
                return null;
            }

            private static T GetProp<T>(Type t, object target, string name)
            {
                var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (p == null) return default;
                object v = p.GetValue(target);
                return v is T typed ? typed : default;
            }
        }
#endif
    }
}
