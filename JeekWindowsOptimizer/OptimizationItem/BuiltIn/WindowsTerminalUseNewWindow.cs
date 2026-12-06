using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetRun;

namespace JeekWindowsOptimizer;

public class WindowsTerminalUseNewWindow : OptimizationItem
{
    public override string GroupNameKey => "Software";
    public override string NameKey => "WindowsTerminalUseNewWindowName";

    public override string DescriptionKey => "WindowsTerminalUseNewWindowDescription";

    private static readonly string SettingsJsonPath = Cmd.ExpandEnvVar(
        @"%USERPROFILE%\AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"
    );

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    private const string DefaultValue = "useNew";

    private static async Task<JsonObject?> LoadSettingsAsync()
    {
        if (!File.Exists(SettingsJsonPath))
            return null;
        try
        {
            var text = await File.ReadAllTextAsync(SettingsJsonPath).ConfigureAwait(false);
            return JsonNode.Parse(text, documentOptions: ParseOptions) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public override async Task Initialize()
    {
        var json = await LoadSettingsAsync();
        if (json == null)
        {
            IsOptimized = true;
            return;
        }

        var current = json["windowingBehavior"]?.GetValue<string>() ?? DefaultValue;
        IsOptimized = current == DefaultValue;
    }

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        // The previous tab/window preference is unknown. Keep this a one-way action.
        if (!value)
            return false;

        var json = await LoadSettingsAsync();
        if (json == null)
            return false;

        json["windowingBehavior"] = DefaultValue;
        await File.WriteAllTextAsync(SettingsJsonPath, json.ToJsonString(WriteOptions)).ConfigureAwait(false);
        return true;
    }
}
