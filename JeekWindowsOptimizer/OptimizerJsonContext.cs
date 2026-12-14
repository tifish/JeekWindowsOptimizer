using System.Text.Json;
using System.Text.Json.Serialization;
using JeekTools;
using JeekWindowsOptimizer.Startup;

namespace JeekWindowsOptimizer;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    Converters = [
        typeof(JsonStringEnumConverter<StorageLocation>),
        typeof(JsonStringEnumConverter<AutoUpdateInterval>),
        typeof(JsonStringEnumConverter<StartupDecision>),
    ])]
[JsonSerializable(typeof(AiPreferences))]
[JsonSerializable(typeof(RelocatedDirectoryRecord))]
[JsonSerializable(typeof(List<RelocatedDirectoryRecord>))]
[JsonSerializable(typeof(MachineSettings))]
[JsonSerializable(typeof(RoamingSettings))]
[JsonSerializable(typeof(StartupLocalSettings))]
[JsonSerializable(typeof(StartupDecisionLedger))]
[JsonSerializable(typeof(StartupDecisionEntry))]
internal sealed partial class OptimizerJsonContext : JsonSerializerContext;
