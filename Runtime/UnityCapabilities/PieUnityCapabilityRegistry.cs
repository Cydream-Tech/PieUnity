#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Pie
{
    public static partial class PieUnityCapabilityRegistry
    {
        private sealed class CapabilityRegistration
        {
            public PieUnityCapabilityDescriptor Descriptor;
            public Func<string, string> Handler;
        }

        private sealed class RuntimeHostRegistration
        {
            public string Namespace = "";
            public string DisplayName = "";
            public readonly HashSet<string> ToolKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> RpcKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> CapabilityNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly Dictionary<string, CapabilityRegistration> RpcMethods = new Dictionary<string, CapabilityRegistration>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, CapabilityRegistration> ToolMethods = new Dictionary<string, CapabilityRegistration>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, RuntimeHostRegistration> RuntimeHosts = new Dictionary<string, RuntimeHostRegistration>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> RuntimeHostDiagnostics = new List<string>();
        private static readonly object SyncRoot = new object();
        private static string _instanceId = "";
        private static string _projectPath = "";
        private static string _mode = "";

        public static void ConfigureContext(string instanceId, string projectPath, string mode)
        {
            lock (SyncRoot)
            {
                _instanceId = instanceId ?? "";
                _projectPath = projectPath ?? "";
                _mode = mode ?? "";
            }
        }

        public static string InstanceId
        {
            get { lock (SyncRoot) return _instanceId; }
        }

        public static string ProjectPath
        {
            get { lock (SyncRoot) return _projectPath; }
        }

        public static string Mode
        {
            get { lock (SyncRoot) return _mode; }
        }

        public static void RegisterRpc(
            string name,
            string ns,
            string description,
            string mode,
            bool readOnly,
            bool deprecated,
            string[] aliases,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string capabilityKind = "host",
            bool convenience = false,
            bool requiresMainThread = true,
            string owner = "",
            string writeScope = "",
            string returns = "",
            string recommendedWorkflow = "",
            string[] examples = null,
            string[] errorCodes = null,
            bool destructive = false,
            bool canTriggerDomainReload = false)
        {
            RegisterBuiltinInternal(
                RpcMethods,
                "rpc",
                name,
                ns,
                description,
                mode,
                readOnly,
                deprecated,
                aliases,
                parameters,
                handler,
                capabilityKind,
                convenience,
                requiresMainThread,
                owner,
                writeScope,
                returns,
                recommendedWorkflow,
                examples,
                errorCodes,
                destructive,
                canTriggerDomainReload);
        }

        public static void RegisterTool(
            string name,
            string ns,
            string description,
            string mode,
            bool readOnly,
            bool deprecated,
            string[] aliases,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string capabilityKind = "host",
            bool convenience = false,
            bool requiresMainThread = true,
            string owner = "",
            string writeScope = "",
            string returns = "",
            string recommendedWorkflow = "",
            string[] examples = null,
            string[] errorCodes = null,
            bool destructive = false,
            bool canTriggerDomainReload = false)
        {
            RegisterBuiltinInternal(
                ToolMethods,
                "tool",
                name,
                ns,
                description,
                mode,
                readOnly,
                deprecated,
                aliases,
                parameters,
                handler,
                capabilityKind,
                convenience,
                requiresMainThread,
                owner,
                writeScope,
                returns,
                recommendedWorkflow,
                examples,
                errorCodes,
                destructive,
                canTriggerDomainReload);
        }

        public static void RegisterProjectTool(
            string name,
            string ns,
            string owner,
            string description,
            bool readOnly,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string writeScope = "project",
            string returns = "",
            string recommendedWorkflow = "",
            string[] examples = null,
            string[] errorCodes = null,
            bool destructive = false,
            bool canTriggerDomainReload = false)
        {
            RegisterTool(
                name,
                ns,
                description,
                "editor",
                readOnly,
                false,
                null,
                parameters,
                handler,
                capabilityKind: "project",
                convenience: false,
                requiresMainThread: true,
                owner: owner,
                writeScope: writeScope,
                returns: returns,
                recommendedWorkflow: recommendedWorkflow,
                examples: examples,
                errorCodes: errorCodes,
                destructive: destructive,
                canTriggerDomainReload: canTriggerDomainReload);
        }

        public static bool TryReplaceRuntimeHost(
            string hostNamespace,
            string hostDisplayName,
            PieUnityCapabilityDescriptor[] descriptors,
            Func<PieUnityCapabilityDescriptor, Func<string, string>> handlerFactory,
            out string error)
        {
            lock (SyncRoot)
            {
                var normalizedNamespace = NormalizeHostNamespace(hostNamespace);
                if (string.IsNullOrWhiteSpace(normalizedNamespace))
                {
                    error = "Runtime host namespace is required.";
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                if (handlerFactory == null)
                {
                    error = $"Runtime host {normalizedNamespace} is missing a handler factory.";
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                var items = descriptors ?? new PieUnityCapabilityDescriptor[0];
                if (items.Length == 0)
                {
                    error = $"Runtime host {normalizedNamespace} did not register any capabilities.";
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                var validationError = ValidateRuntimeHostDescriptors(normalizedNamespace, items);
                if (!string.IsNullOrWhiteSpace(validationError))
                {
                    error = validationError;
                    AppendRuntimeHostDiagnostic(error);
                    return false;
                }

                RemoveRuntimeHostLocked(normalizedNamespace);
                var registration = new RuntimeHostRegistration
                {
                    Namespace = normalizedNamespace,
                    DisplayName = string.IsNullOrWhiteSpace(hostDisplayName) ? normalizedNamespace : hostDisplayName.Trim(),
                };

                for (var i = 0; i < items.Length; i++)
                {
                    var descriptor = CloneDescriptor(items[i]);
                    descriptor.source = "runtime_host";
                    descriptor.hostNamespace = normalizedNamespace;
                    descriptor.hostDisplayName = registration.DisplayName;
                    descriptor.ns = string.IsNullOrWhiteSpace(descriptor.ns) ? normalizedNamespace : descriptor.ns;
                    descriptor.mode = string.IsNullOrWhiteSpace(descriptor.mode) ? "runtime" : descriptor.mode;
                    descriptor.availableIn = descriptor.mode;
                    descriptor.aliases = descriptor.aliases ?? new string[0];
                    descriptor.parameters = descriptor.parameters ?? new PieUnityParameterDescriptor[0];
                    descriptor.examples = descriptor.examples ?? new string[0];
                    descriptor.errorCodes = descriptor.errorCodes ?? new string[0];

                    var handler = handlerFactory(descriptor);
                    if (handler == null)
                    {
                        error = $"Runtime host {normalizedNamespace} did not provide a handler for capability {descriptor.name}.";
                        AppendRuntimeHostDiagnostic(error);
                        RemoveRuntimeHostLocked(normalizedNamespace);
                        return false;
                    }

                    RegisterRegistrationLocked(
                        string.Equals(descriptor.kind, "rpc", StringComparison.OrdinalIgnoreCase) ? RpcMethods : ToolMethods,
                        descriptor,
                        handler,
                        descriptor.kind,
                        descriptor.aliases,
                        registration);
                }

                RuntimeHosts[normalizedNamespace] = registration;
                error = "";
                return true;
            }
        }

        public static void UnregisterRuntimeHost(string hostNamespace)
        {
            lock (SyncRoot)
            {
                RemoveRuntimeHostLocked(NormalizeHostNamespace(hostNamespace));
            }
        }

        public static void ResetRuntimeHosts()
        {
            lock (SyncRoot)
            {
                var namespaces = RuntimeHosts.Keys.ToArray();
                for (var i = 0; i < namespaces.Length; i++)
                    RemoveRuntimeHostLocked(namespaces[i]);
                RuntimeHosts.Clear();
                RuntimeHostDiagnostics.Clear();
            }
        }

        /// <summary>
        /// Entries registered by the bootstrap's RegisterRuntimeCapabilities
        /// close over the PieRunner instance; leaving them in the static
        /// registry after the runner is destroyed would serve stale handlers
        /// through the manifest. Only runner-exclusive names are removed:
        /// chat_send / chat_get_state / chat_get_messages also have
        /// editor-window registrations under the same names (last
        /// registration wins) and must survive runtime shutdown — that dual
        /// registration is a pre-existing design to revisit.
        /// </summary>
        public static void UnregisterRuntimeRunnerCapabilities()
        {
            lock (SyncRoot)
            {
                RpcMethods.Remove("runner.get_state");
                RpcMethods.Remove("runner.get_policy");
                // skills_reload / skills_install moved to tool kind for
                // editor/player call-syntax parity.
                ToolMethods.Remove("skills_reload");
                ToolMethods.Remove("skills_install");
                ToolMethods.Remove("chat_abort");
            }
        }

        public static string[] GetRegisteredRuntimeHostNamespaces()
        {
            lock (SyncRoot)
            {
                return RuntimeHosts.Keys
                    .OrderBy((item) => item, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }

        public static int GetRuntimeHostCount()
        {
            lock (SyncRoot)
                return RuntimeHosts.Count;
        }

        public static int GetRuntimeHostCapabilityCount()
        {
            lock (SyncRoot)
                return RuntimeHosts.Values.Sum((entry) => entry.CapabilityNames.Count);
        }

        public static string[] GetRuntimeHostDiagnostics()
        {
            lock (SyncRoot)
                return RuntimeHostDiagnostics.ToArray();
        }

        public static bool TryInvokeRpc(string name, string argsJson, out string resultJson, out string error, out bool handlerInvoked)
        {
            return TryInvoke("rpc", RpcMethods, name, argsJson, out resultJson, out error, out handlerInvoked);
        }

        public static bool TryInvokeTool(string name, string argsJson, out string resultJson, out string error, out bool handlerInvoked)
        {
            return TryInvoke("tool", ToolMethods, name, argsJson, out resultJson, out error, out handlerInvoked);
        }

        public static bool HasTool(string name)
        {
            lock (SyncRoot)
                return ToolMethods.ContainsKey(name ?? "");
        }

        public static bool HasRpc(string name)
        {
            lock (SyncRoot)
                return RpcMethods.ContainsKey(name ?? "");
        }

        public static PieUnityCapabilityDescriptor[] GetManifestEntries(string filterNamespace, string filterName)
        {
            lock (SyncRoot)
            {
                var all = RpcMethods.Values
                    .Concat(ToolMethods.Values)
                    .Select((entry) => entry.Descriptor)
                    .GroupBy((entry) => $"{entry.kind}:{entry.name}", StringComparer.OrdinalIgnoreCase)
                    .Select((group) => group.First())
                    .OrderBy((entry) => entry.kind, StringComparer.Ordinal)
                    .ThenBy((entry) => entry.name, StringComparer.Ordinal)
                    .ToArray();

                if (!string.IsNullOrWhiteSpace(filterName))
                {
                    return all.Where((entry) => string.Equals(entry.name, filterName, StringComparison.OrdinalIgnoreCase)).ToArray();
                }

                if (!string.IsNullOrWhiteSpace(filterNamespace))
                {
                    return all.Where((entry) => string.Equals(entry.ns, filterNamespace, StringComparison.OrdinalIgnoreCase)).ToArray();
                }

                return all;
            }
        }

        public static string BuildManifestJson(string filterNamespace, string filterName)
        {
            var instanceId = InstanceId;
            var projectPath = ProjectPath;
            var mode = Mode;
            if (!string.IsNullOrWhiteSpace(filterNamespace) || !string.IsNullOrWhiteSpace(filterName))
            {
                var detail = new PieUnityManifestDetail
                {
                    instanceId = instanceId,
                    projectPath = projectPath,
                    projectName = DeriveProjectName(projectPath),
                    productName = PieUnityCapabilitiesBootstrap.UnityProductName ?? "",
                    applicationIdentifier = PieUnityCapabilitiesBootstrap.ApplicationIdentifier ?? "",
                    mode = mode,
                    filterNamespace = filterNamespace ?? "",
                    filterName = filterName ?? "",
                    capabilities = GetManifestEntries(filterNamespace, filterName),
                };
                return JsonUtility.ToJson(detail, true);
            }

            var entries = GetManifestEntries(null, null);
            var namespaces = entries
                .Select((entry) => entry.ns)
                .Where((entry) => !string.IsNullOrWhiteSpace(entry))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy((entry) => entry, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var summary = new PieUnityManifestSummary
            {
                instanceId = instanceId,
                projectPath = projectPath,
                projectName = DeriveProjectName(projectPath),
                productName = PieUnityCapabilitiesBootstrap.UnityProductName ?? "",
                applicationIdentifier = PieUnityCapabilitiesBootstrap.ApplicationIdentifier ?? "",
                mode = mode,
                namespaces = namespaces,
                stableTools = entries.Count((entry) => string.Equals(entry.kind, "tool", StringComparison.OrdinalIgnoreCase) && !entry.deprecated),
                deprecatedAliases = entries.Count((entry) => entry.deprecated),
            };
            return JsonUtility.ToJson(summary, true);
        }

        private static bool TryInvoke(
            string kind,
            Dictionary<string, CapabilityRegistration> source,
            string name,
            string argsJson,
            out string resultJson,
            out string error,
            out bool handlerInvoked)
        {
            lock (SyncRoot)
            {
                // Structured dispatch outcome: a lookup miss (nothing executed)
                // is reported separately from a handler failure, so callers can
                // safely fall through to another dispatch layer only when no
                // handler ran — handler error text can never spoof a miss and
                // cause a side-effecting handler to re-run.
                handlerInvoked = false;
                if (!source.TryGetValue(name ?? "", out var registration))
                {
                    resultJson = "null";
                    error = $"Capability not found: {name}";
                    PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {kind} {name} failed: {error}");
                    return false;
                }

                if (!ValidateParameters(registration.Descriptor?.parameters, argsJson, out var validationError))
                {
                    handlerInvoked = true;
                    resultJson = "null";
                    error = validationError;
                    PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {kind} {name} rejected: {validationError}");
                    return false;
                }

                try
                {
                    handlerInvoked = true;
                    resultJson = registration.Handler(argsJson ?? "{}") ?? "null";
                    error = "";
                    return true;
                }
                catch (Exception ex)
                {
                    resultJson = "null";
                    error = ex.Message;
                    PieDiagnostics.Warning($"[PieUnityCapabilityRegistry] {kind} {name} failed: {ex.Message}");
                    return false;
                }
            }
        }

        private static void RegisterBuiltinInternal(
            Dictionary<string, CapabilityRegistration> source,
            string kind,
            string name,
            string ns,
            string description,
            string capabilityMode,
            bool readOnly,
            bool deprecated,
            string[] aliases,
            PieUnityParameterDescriptor[] parameters,
            Func<string, string> handler,
            string capabilityKind,
            bool convenience,
            bool requiresMainThread,
            string capabilityOwner,
            string writeScope,
            string returnValue,
            string recommendedWorkflow,
            string[] examples,
            string[] errorCodes,
            bool destructive,
            bool canTriggerDomainReload)
        {
            lock (SyncRoot)
            {
                var descriptor = new PieUnityCapabilityDescriptor();
                descriptor.kind = kind;
                descriptor.name = name;
                descriptor.ns = ns;
                descriptor.description = description;
                descriptor.mode = capabilityMode;
                descriptor.availableIn = capabilityMode;
                descriptor.capabilityKind = capabilityKind ?? "host";
                descriptor.source = "unity_builtin";
                descriptor.owner = capabilityOwner ?? "";
                descriptor.writeScope = writeScope ?? "";
                descriptor.returns = returnValue ?? "";
                descriptor.recommendedWorkflow = recommendedWorkflow ?? "";
                descriptor.examples = examples ?? new string[0];
                descriptor.errorCodes = errorCodes ?? new string[0];
                descriptor.readOnly = readOnly;
                descriptor.deprecated = deprecated;
                descriptor.convenience = convenience;
                descriptor.requiresMainThread = requiresMainThread;
                descriptor.destructive = destructive;
                descriptor.editorOnly = string.Equals(capabilityMode, "editor", StringComparison.OrdinalIgnoreCase);
                descriptor.runtimeOnly = string.Equals(capabilityMode, "runtime", StringComparison.OrdinalIgnoreCase);
                descriptor.canTriggerDomainReload = canTriggerDomainReload;
                descriptor.aliases = aliases ?? new string[0];
                descriptor.parameters = parameters ?? new PieUnityParameterDescriptor[0];

                RegisterRegistrationLocked(source, descriptor, handler, kind, descriptor.aliases, null);
            }
        }

        private static void RegisterRegistrationLocked(
            Dictionary<string, CapabilityRegistration> source,
            PieUnityCapabilityDescriptor descriptor,
            Func<string, string> handler,
            string kind,
            string[] aliases,
            RuntimeHostRegistration runtimeHost)
        {
            var registration = new CapabilityRegistration
            {
                Descriptor = descriptor,
                Handler = handler,
            };

            source[descriptor.name] = registration;
            if (runtimeHost != null)
            {
                runtimeHost.CapabilityNames.Add(descriptor.name);
                TrackRuntimeHostKey(runtimeHost, descriptor.kind, descriptor.name);
            }

            if (aliases == null)
                return;

            for (var i = 0; i < aliases.Length; i++)
            {
                var alias = aliases[i];
                if (string.IsNullOrWhiteSpace(alias))
                    continue;
                source[alias] = registration;
                if (runtimeHost != null)
                    TrackRuntimeHostKey(runtimeHost, descriptor.kind, alias);
            }
        }

    }
}

#endif
