using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Output the operator cannot read like Kubernetes is refused in every mode. The refusal names that cause and the
///     chart, not one of the checks that cannot judge such output.
/// </summary>
internal class UnreadableOutputTests : EveryWorkloadKindTestsBase
{
    private static readonly string ShortFormMapping = Deployment("      nodeSelector: {disk: ssd}\n");

    public static IEnumerable<Func<WorkloadTypeDto>> EveryWorkloadKind() =>
        EveryKind().Select(workloadKind => (Func<WorkloadTypeDto>)(() => workloadKind));

    [Test]
    [MethodDataSource(nameof(EveryWorkloadKind))]
    public async Task AShortFormMapping_InAudit_IsRefusedForWhatItIs(WorkloadTypeDto workloadKind)
    {
        var refusal = await Assert.That(async () =>
                await Deploy(workloadKind, WorkloadAllowListMode.Audit, ShortFormMapping))
            .Throws<RenderedOutputUnreadableException>();

        await Assert.That(refusal!.Message).Contains($"chart '{ChartOf(workloadKind)}'");
        await Assert.That(refusal.Message).Contains("cannot be read strictly");
        await Assert.That(refusal.Message).Contains("a flow mapping with entries");
        await Assert.That(refusal.Message).DoesNotContain("MCP server");
        await NothingWasWritten();
    }
}
