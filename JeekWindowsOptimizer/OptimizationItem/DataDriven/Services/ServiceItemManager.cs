using JeekTools;

namespace JeekWindowsOptimizer;

public static class ServiceItemManager
{
    public static List<ServiceItem> Items { get; private set; } = [];

    public static async Task Load()
    {
        var tabFile = new TabFile();
        if (!await tabFile.LoadAsync(Path.Join(AppPaths.ProgramDir, @"Data\ServiceItems.tab")))
            return;

        var candidates = new List<ServiceItem>();
        foreach (var row in tabFile.Rows.Skip(1))
        {
            if (row.Count != 6)
                throw new InvalidDataException(
                    $"ServiceItems.tab: expected 6 columns but got {row.Count} in row: {string.Join('\t', row)}"
                );

            var groupNameKey = row[0];
            var nameKey = row[1] + "Name";
            var descriptionKey = row[1] + "Description";
            if (!Enum.TryParse(row[2], out OptimizationItemCategory category))
                category = OptimizationItemCategory.Default;
            var serviceName = row[3];
            if (!Enum.TryParse(row[4], true, out WindowsService.StartMode defaultStartMode))
                throw new InvalidDataException(
                    $"ServiceItems.tab: invalid DefaultStartMode '{row[4]}' for service '{serviceName}'"
                );
            if (!Enum.TryParse(row[5], true, out WindowsService.StartMode targetStartMode))
                throw new InvalidDataException(
                    $"ServiceItems.tab: invalid TargetStartMode '{row[5]}' for service '{serviceName}'"
                );

            var item = new ServiceItem(
                groupNameKey,
                nameKey,
                descriptionKey,
                category,
                serviceName,
                defaultStartMode,
                targetStartMode
            );

            candidates.Add(item);
        }

        // Skip services that are not installed on this machine (e.g. Fax on some
        // Windows 11 SKUs); otherwise they show up but can never be optimized.
        // Checked together, keeping the table order.
        var exists = await Task.WhenAll(candidates.Select(item => item.ServiceExists()));
        Items = [.. candidates.Where((_, index) => exists[index])];
    }
}
