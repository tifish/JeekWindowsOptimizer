using JeekTools;

namespace JeekWindowsOptimizer;

public static class DriverItemManager
{
    public static List<DriverItem> Items { get; private set; } = [];

    public static async Task Load()
    {
        var tabFile = new TabFile();
        if (!await tabFile.LoadAsync(Path.Join(AppPaths.ProgramDir, @"Data\DriverItems.tab")))
            return;

        var itemsDict = new Dictionary<string, DriverItem>();

        foreach (var row in tabFile.Rows.Skip(1))
        {
            if (row.Count != 5)
                continue;

            var index = -1;

            var groupNameKey = row[++index];
            var nameKey = row[++index] + "Name";
            var descriptionKey = row[index] + "Description";
            if (!Enum.TryParse<OptimizationItemCategory>(row[++index], out var category))
                category = OptimizationItemCategory.Default;
            var kind = row[++index];
            var value = row[++index];

            if (string.IsNullOrWhiteSpace(value))
                continue;

            var isService = kind.Equals("Service", StringComparison.OrdinalIgnoreCase);
            var isDriver = !isService && kind.Equals("Driver", StringComparison.OrdinalIgnoreCase);
            if (!isService && !isDriver)
                continue;

            if (!itemsDict.TryGetValue(nameKey, out var item))
            {
                item = new DriverItem(groupNameKey, nameKey, descriptionKey)
                {
                    Category = category,
                };
                itemsDict[nameKey] = item;
            }

            if (isService)
                item.ServiceNames.Add(value);
            else
                item.DriverPathPatterns.Add(value);
        }
        Items = [.. itemsDict.Values];
    }
}
