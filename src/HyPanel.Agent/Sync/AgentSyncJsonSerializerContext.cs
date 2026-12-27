using System.Text.Json.Serialization;
using HyPanel.Agent.Backends.Infrastructure;
using HyPanel.Agent.Updates;
using HyPanel.Shared.Contracts;

namespace HyPanel.Agent;

// Disk state and the wire protocol share the same contracts. Generate a single set of metadata for both.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AgentEnrollmentRequest))]
[JsonSerializable(typeof(AgentEnrollmentResponse))]
[JsonSerializable(typeof(AgentSyncRequest))]
[JsonSerializable(typeof(AgentSyncResponse))]
[JsonSerializable(typeof(AgentWatchResponse))]
[JsonSerializable(typeof(BackendInstanceMetadata))]
[JsonSerializable(typeof(AgentLocalState))]
[JsonSerializable(typeof(AgentCommandStoreState))]
[JsonSerializable(typeof(AgentUsageStoreState))]
[JsonSerializable(typeof(AgentUpdateLocalState))]
internal sealed partial class AgentSyncJsonSerializerContext : JsonSerializerContext;
