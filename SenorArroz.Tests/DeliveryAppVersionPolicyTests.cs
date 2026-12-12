using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Moq;
using SenorArroz.API.Infrastructure;
using SenorArroz.API.Middleware;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using System.Security.Claims;

namespace SenorArroz.Tests;

public class DeliveryAppVersionPolicyTests
{
    private static readonly DeliveryAppClientVersion ValidClient = new(
        "1.2.5",
        11,
        DeliveryAppVersionOptions.RequiredPackageName);

    [Theory]
    [InlineData("1.2.5", 11, false)]
    [InlineData("1.2.5", 15, false)]
    [InlineData("1.2.4", 11, true)]
    [InlineData("1.2.6", 11, true)]
    [InlineData("1.2.5", 10, true)]
    public void Evaluate_EnforcesExactVersionAndMinimumBuild(
        string version,
        int build,
        bool updateRequired)
    {
        var result = CreatePolicy().Evaluate(new DeliveryAppClientVersion(
            version,
            build,
            DeliveryAppVersionOptions.RequiredPackageName));

        Assert.Equal(updateRequired, result.UpdateRequired);
    }

    [Theory]
    [InlineData("1.2.5", 41, false)]
    [InlineData("1.2.6", 42, false)]
    [InlineData("1.2.6", 10, true)]
    [InlineData("1.2.7", 43, true)]
    [InlineData(null, 42, true)]
    public void Evaluate_AllowsConfiguredVersionWithSameMinimumBuild(
        string? version,
        int build,
        bool updateRequired)
    {
        var policy = new DeliveryAppVersionPolicy(Options.Create(new DeliveryAppVersionOptions
        {
            AdditionalSupportedVersionName = "1.2.6"
        }));
        var client = ValidClient with { VersionName = version, BuildNumber = build };

        Assert.Equal(updateRequired, policy.Evaluate(client).UpdateRequired);
    }

    [Theory]
    [InlineData("1.2.5", 11, 44, false)]
    [InlineData("1.2.6", 43, 44, false)]
    [InlineData("2.1.0", 44, 44, false)]
    [InlineData("2.1.0", 43, 44, true)]
    [InlineData("2.1.0", 44, 0, true)]
    [InlineData("2.1.1", 45, 44, true)]
    public void Evaluate_AdmitsConfiguredCandidateWithoutChangingTheInstalledVersions(
        string version, int build, int candidateMinimum, bool updateRequired)
    {
        var policy = new DeliveryAppVersionPolicy(Options.Create(new DeliveryAppVersionOptions
        {
            AdditionalSupportedVersionName = "1.2.6",
            CandidateVersionName = "2.1.0",
            MinimumCandidateBuildNumber = candidateMinimum
        }));
        var client = ValidClient with { VersionName = version, BuildNumber = build };
        Assert.Equal(updateRequired, policy.Evaluate(client).UpdateRequired);
        Assert.True(policy.Evaluate(client with { PackageName = "com.senorarroz.domicilios_piloto" }).UpdateRequired);
    }

    [Fact]
    public void Evaluate_MissingHeaders_RequiresUpdate()
    {
        Assert.True(CreatePolicy().Evaluate(null).UpdateRequired);
    }

    [Fact]
    public void Evaluate_WrongPackage_RequiresUpdate()
    {
        var result = CreatePolicy().Evaluate(
            ValidClient with { PackageName = "com.example.delivery" });

        Assert.True(result.UpdateRequired);
    }

    [Fact]
    public async Task Middleware_DeliverymanWithMissingHeaders_ReturnsUpdateException()
    {
        var context = AuthenticatedContext("Deliveryman");
        var middleware = new DeliveryAppVersionMiddleware(_ => Task.CompletedTask);

        await Assert.ThrowsAsync<DeliveryAppUpdateRequiredException>(
            () => middleware.InvokeAsync(context, CreatePolicy(), CreateAuthRepository()));
    }

    [Theory]
    [InlineData("/hubs/orders", "1.2.5", true)]
    [InlineData("/hubs/orders/negotiate", "1.2.5", true)]
    [InlineData("/hubs/orders", "1.2.4", false)]
    [InlineData("/api/orders", "1.2.5", false)]
    [InlineData("/hubs/orders-other", "1.2.5", false)]
    public async Task Middleware_VersionQueryIsLimitedToOrderHub(string path, string version, bool accepted)
    {
        var context = AuthenticatedContext("Deliveryman");
        context.Request.Path = path;
        context.Request.QueryString = new QueryString($"?version={version}&build=24&packageName={DeliveryAppVersionOptions.RequiredPackageName}");
        var called = false;
        var middleware = new DeliveryAppVersionMiddleware(_ => { called = true; return Task.CompletedTask; });
        if (accepted)
            await middleware.InvokeAsync(context, CreatePolicy(), CreateAuthRepository());
        else
            await Assert.ThrowsAsync<DeliveryAppUpdateRequiredException>(() => middleware.InvokeAsync(context, CreatePolicy(), CreateAuthRepository()));
        Assert.Equal(accepted, called);
    }

    [Fact]
    public async Task Middleware_WebDeliveryman_DoesNotRequireFlutterHeaders()
    {
        var called = false;
        var context = AuthenticatedContext("Deliveryman");
        context.Request.Headers[DeliveryAppVersionHeaders.Client] =
            DeliveryAppVersionHeaders.WebClient;
        var middleware = new DeliveryAppVersionMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, CreatePolicy(), CreateAuthRepository(true));

        Assert.True(called);
    }

    [Fact]
    public async Task Middleware_WebDeliverymanWithoutPermission_IsForbidden()
    {
        var context = AuthenticatedContext("Deliveryman");
        context.Request.Headers[DeliveryAppVersionHeaders.Client] =
            DeliveryAppVersionHeaders.WebClient;
        var middleware = new DeliveryAppVersionMiddleware(_ => Task.CompletedTask);

        await Assert.ThrowsAsync<DeliverymanWebAccessDeniedException>(
            () => middleware.InvokeAsync(context, CreatePolicy(), CreateAuthRepository()));
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Superadmin")]
    [InlineData("Cashier")]
    [InlineData("Kitchen")]
    public async Task Middleware_OtherRoles_DoNotRequireFlutterHeaders(string role)
    {
        var called = false;
        var context = AuthenticatedContext(role);
        var middleware = new DeliveryAppVersionMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, CreatePolicy(), CreateAuthRepository());

        Assert.True(called);
    }

    private static DeliveryAppVersionPolicy CreatePolicy()
    {
        return new DeliveryAppVersionPolicy(Options.Create(new DeliveryAppVersionOptions()));
    }

    private static DefaultHttpContext AuthenticatedContext(string role)
    {
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, "7")],
            "test"));
        return context;
    }

    private static IAuthRepository CreateAuthRepository(bool webAccessEnabled = false)
    {
        var repository = new Mock<IAuthRepository>();
        repository
            .Setup(candidate => candidate.CanDeliverymanAccessWebAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(webAccessEnabled);
        return repository.Object;
    }
}
