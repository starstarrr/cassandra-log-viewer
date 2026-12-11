using Grpc.Health.V1;

namespace LogShip.Tests;

/// <summary>The gRPC health service that the Kubernetes readiness probe calls.</summary>
public class HealthTests
{
    [Theory]
    [InlineData("green")]
    [InlineData("yellow")]
    public async Task ServingWhileOpenSearchClusterIsUsable(string status)
    {
        using var host = new IngestHost();
        host.OpenSearch.ClusterStatus = status;

        var reply = await host.CreateHealthClient().CheckAsync(new HealthCheckRequest());

        Assert.Equal(HealthCheckResponse.Types.ServingStatus.Serving, reply.Status);
    }

    [Fact]
    public async Task NotServingWhenClusterIsRed()
    {
        using var host = new IngestHost();
        host.OpenSearch.ClusterStatus = "red";

        var reply = await host.CreateHealthClient().CheckAsync(new HealthCheckRequest());

        Assert.Equal(HealthCheckResponse.Types.ServingStatus.NotServing, reply.Status);
    }

    [Fact]
    public async Task NotServingWhenOpenSearchIsUnreachableThenRecovers()
    {
        using var host = new IngestHost();
        var health = host.CreateHealthClient();

        host.OpenSearch.ClusterStatus = null;
        var down = await health.CheckAsync(new HealthCheckRequest());
        host.OpenSearch.ClusterStatus = "green";
        var up = await health.CheckAsync(new HealthCheckRequest());

        Assert.Equal(HealthCheckResponse.Types.ServingStatus.NotServing, down.Status);
        Assert.Equal(HealthCheckResponse.Types.ServingStatus.Serving, up.Status);
    }
}
