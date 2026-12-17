namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>Unchanged output of helm, kept in <c>RenderedCharts/</c>.</summary>
internal static class RenderedChartFile
{
    /// <summary>
    ///     <c>helm show crds</c> 4.2.4, the version of the operator image, for a chart with four <c>crds/</c> files, of
    ///     which three have no leading <c>---</c> and one no line end. Helm 4.3.3 prints the same bytes.
    /// </summary>
    public const string CrdFilesWithoutSeparator = "helm-4.2.4-show-crds-files-without-separator.yaml";

    /// <summary>The same for a chart whose only <c>crds/</c> file is in a sub-chart its values switch off.</summary>
    public const string CrdFileOfASwitchedOffSubChart = "helm-4.2.4-show-crds-switched-off-sub-chart.yaml";

    public static async Task<string> ReadAsync(string fileName)
    {
        var resourceName = $"{typeof(RenderedChartFile).Namespace}.RenderedCharts.{fileName}";
        await using var stream = typeof(RenderedChartFile).Assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
