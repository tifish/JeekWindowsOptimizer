// Run from the repository root with dotnet run --file tools/CheckLocalization.cs.
// Keep source inspection out of the shipped AOT app. The MCP localization_probe
// checks the runtime catalogs and keys built by item constructors.
#:package Microsoft.CodeAnalysis.CSharp@5.0.0

using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var keys = File.ReadLines("bin/Data/Languages.tab").Skip(1).Select(line => line.Split('\t'))
    .Where(row => row.Length == 3 && !row.Any(string.IsNullOrWhiteSpace))
    .Select(row => row[0]).ToHashSet(StringComparer.Ordinal);
var references = new HashSet<string>(StringComparer.Ordinal);
var missing = new SortedSet<string>();
foreach (var file in Directory.EnumerateFiles("JeekWindowsOptimizer", "*", SearchOption.AllDirectories))
{
    var parts = file.Split(Path.DirectorySeparatorChar);
    if (parts.Any(part => part is "obj" or "bin"))
        continue;

    void Check(string key)
    {
        references.Add(key);
        if (!keys.Contains(key))
            missing.Add($"{file}: {key}");
    }

    if (file.EndsWith(".axaml"))
    {
        foreach (var element in XDocument.Load(file).Descendants())
        {
            foreach (var attr in element.Attributes())
                foreach (Match match in Regex.Matches(attr.Value, @"\{\w+:Localize\s+([^}\s]+)\s*\}"))
                    Check(match.Groups[1].Value);
            if (element.Attribute("Command")?.Value.Contains("SetHibernationModeCommand") == true)
            {
                var mode = element.Attribute("CommandParameter")!.Value;
                Check("HibernationMode" + mode);
                Check("HibernationConfirm" + mode);
            }
        }
        continue;
    }
    if (!file.EndsWith(".cs"))
        continue;

    var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
    var fileName = Path.GetFileName(file);
    foreach (var literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
    {
        if (!literal.IsKind(SyntaxKind.StringLiteralExpression))
            continue;
        var key = literal.Token.ValueText;
        // Follow result expressions, not conditions, switch patterns or concatenation fragments.
        SyntaxNode value = literal;
        while (value.Parent is ParenthesizedExpressionSyntax or SwitchExpressionArmSyntax or SwitchExpressionSyntax
            || value.Parent is ConditionalExpressionSyntax choice && choice.Condition != value
            || value.Parent?.IsKind(SyntaxKind.CoalesceExpression) == true)
            value = value.Parent;

        if (value.Parent is ArgumentSyntax arg && arg.Parent?.Parent is InvocationExpressionSyntax call)
        {
            var index = call.ArgumentList.Arguments.IndexOf(arg);
            var method = call.Expression.GetLastToken().ValueText;
            if (index == 0 && (call.Expression.ToString().EndsWith("Localizer.Get", StringComparison.Ordinal) ||
                method is "SetStatus" or "BeginTemporaryStatus" or "FormatKey" or "SetPreparingDetail" or "ReportPreparingItem"))
                Check(key);
            if (index == 1 && method is "ReportPreparingBytes" or "ReportPreparingItems")
                Check(key);
            if (index == 0 && method == "SetError" && key.StartsWith("Startup"))
            {
                Check(key);
                Check(key + "Short");
            }
            if (index == 0 && method == "ReclaimableTemplate")
            {
                Check(key);
                Check(key + "UpTo");
            }
            if (index == 0 && method == "SetState" && fileName == "AiAssistantViewModel.cs")
                Check("Ai" + key);
            if (fileName == "DiskPathGuard.cs" && (method, index) is ("Blocked", 1) or ("AddHighRisk", 0))
                Check("DiskTreeGuard" + key);
        }
        if (parts.Contains("Mcp"))
            continue; // Probe fixtures also have synthetic IDs such as SelectionProbe.

        var target = value.Parent switch
        {
            ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax prop } => prop.Identifier.ValueText,
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } => variable.Identifier.ValueText,
            AssignmentExpressionSyntax assignment => assignment.Left.GetLastToken().ValueText,
            ArgumentSyntax named => named.NameColon?.Name.Identifier.ValueText,
            _ => null,
        };
        if (target != null && Regex.IsMatch(target, @"(Name|Description|Status|Failure|Detail|Reason|Label|Format|Message)Key$", RegexOptions.IgnoreCase))
            Check(key);
        if (target == "key" && fileName is "DiskSpaceCleanConfirmViewModel.cs" or "DiskSpaceMoveConfirmViewModel.cs"
            || fileName == "AiAssistantService.cs" && target is "status" or "hint"
            || key.Length > 0 && value.Parent is ArgumentSyntax { Parent.Parent: ObjectCreationExpressionSyntax creation }
                && creation.Type.ToString() == "DiskTreeQuickJumpItem" && creation.ArgumentList!.Arguments[0].Expression == value)
            Check(key);
        if (fileName == "DiskPathGuard.cs" && target == "primaryCode")
            Check("DiskTreeGuard" + key);
        if (fileName == "HibernationDiskSpaceItem.cs" && key == "Unknown")
            Check("HibernationMode" + key);
        if (fileName == "AiItemContext.cs" && literal.Ancestors().OfType<MethodDeclarationSyntax>()
            .Any(m => m.Identifier.ValueText is "Items" or "FromDiskTreeRow"))
        {
            Check("AiKind" + key);
            Check("AiQuestion" + key);
        }
    }
}
foreach (var error in missing)
    Console.Error.WriteLine(error);
Console.WriteLine($"{references.Count} distinct source keys, {missing.Count} missing or incomplete references.");
return missing.Count == 0 && references.Count > 0 ? 0 : 1;
