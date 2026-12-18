using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

internal class WorkloadChartCrdsTests
{
    private const string Definition =
        "apiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\nmetadata:\n  name: things.example.io\n" +
        "spec:\n  versions:\n    - schema:\n        openAPIV3Schema:\n          properties:\n            kind:\n              type: string\n" +
        "            list:\n              items:\n                type: string\n";

    private const string QuotedDefinition =
        "\"apiVersion\": \"apiextensions.k8s.io/v1\"\n'kind': \"CustomResourceDefinition\"\n" +
        "metadata:\n  name: things.example.io\n";

    private const string Pod = "apiVersion: v1\nkind: Pod\nmetadata:\n  name: runner\n";

    [Test]
    [Arguments("")]
    [Arguments("---\n" + Definition)]
    [Arguments("---\n# first\n" + Definition + "--- # second\n" + Definition + "---\n")]
    [Arguments("---\n" + QuotedDefinition)]
    public async Task Definitions_AreAccepted(string crdFiles) =>
        await Assert.That(WorkloadChartCrds.Violations(crdFiles)).IsEmpty();

    [Test]
    [Arguments("---\n" + Pod)]
    [Arguments("---\n" + Definition + "---\n" + Pod)]
    [Arguments("---\napiVersion: example.io/v1\nkind: CustomResourceDefinition\nmetadata:\n  name: x\n")]
    [Arguments("---\napiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: Pod\n    metadata:\n      name: x\n")]
    [Arguments("---\n" + Definition + "items:\n  - apiVersion: v1\n    kind: Pod\n    metadata:\n      name: x\n")]
    [Arguments("---\n{\"apiVersion\":\"apiextensions.k8s.io/v1\",\"kind\":\"CustomResourceDefinition\"}{\"apiVersion\":\"v1\",\"kind\":\"Pod\"}\n")]
    [Arguments("---\n" + Definition + "--- text\n" + Pod)]
    [Arguments("---\n" + Definition + "---text: 1\n" + Pod)]
    [Arguments("---\n- " + "apiVersion: v1\n")]
    [Arguments("---\n\tnot: [yaml\n")]
    [Arguments("---\n{\"apiVersion\":\"apiextensions.k8s.io/v1\",\"kind\":\"CustomResourceDefinition\"}\n")]
    [Arguments("---\n" + Definition + "'items':\n  - apiVersion: v1\n    kind: Pod\n    metadata:\n      name: x\n")]
    [Arguments("---#: '\na: '\n" + Pod + "b: '\n" + Definition + "# '\n")]
    [Arguments("---\n" + Definition + "---\u00A0\n" + Definition)]
    [Arguments("---\n" + Definition + "...\n" + Definition)]
    [Arguments("---\n" + Definition + "#\u0085---\n" + Definition)]
    [Arguments("---\n" + Definition + "status: &status {}\n")]
    public async Task EverythingElse_IsRefused(string crdFiles) =>
        await Assert.That(WorkloadChartCrds.Violations(crdFiles)).IsNotEmpty();

    [Test]
    [Arguments(RenderedChartFile.CrdFilesWithoutSeparator)]
    [Arguments(RenderedChartFile.CrdFileOfASwitchedOffSubChart)]
    public async Task TheRealOutputOfHelm_IsAccepted(string fileName) =>
        await Assert.That(WorkloadChartCrds.Violations(await RenderedChartFile.ReadAsync(fileName))).IsEmpty();

    [Test]
    [Arguments("firsts")]
    [Arguments("seconds")]
    [Arguments("thirds")]
    [Arguments("fourths")]
    public async Task EveryFileInTheRealOutput_IsJudged(string definitionName)
    {
        var crdFiles = await RenderedChartFile.ReadAsync(RenderedChartFile.CrdFilesWithoutSeparator);
        var metadata = $"kind: CustomResourceDefinition\nmetadata:\n  name: {definitionName}.example.io\n";
        var otherObject = crdFiles.Replace(metadata, metadata.Replace("CustomResourceDefinition", "Pod"));

        await Assert.That(otherObject).IsNotEqualTo(crdFiles);
        await Assert.That(WorkloadChartCrds.Violations(otherObject).Count).IsEqualTo(1);
    }
}
