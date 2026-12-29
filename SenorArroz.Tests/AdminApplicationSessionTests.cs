using AutoMapper;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SenorArroz.API.Controllers;
using SenorArroz.API.Infrastructure;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Auth.Commands;
using SenorArroz.Application.Features.Auth;
using SenorArroz.Application.Features.Auth.DTOs;
using SenorArroz.Application.Features.Users.Commands;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Services;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;
using SenorArroz.Infrastructure.Services;
using Testcontainers.PostgreSql;

namespace SenorArroz.Tests;

public sealed class AdminApplicationSessionTests
{
    [Fact]
    public async Task StaffMfa_WebReturnsTrustOnlyAsAHostScopedHttpOnlyCookie()
    {
        const string cookieName = "__Host-staff-trusted-device";
        var context = new DefaultHttpContext();
        context.Request.Headers[DeliveryAppVersionHeaders.Client] = DeliveryAppVersionHeaders.WebClient;
        context.Request.Headers.Cookie = $"{cookieName}=previous";
        var mediator = new Mock<IMediator>();
        mediator.Setup(x => x.Send(It.Is<LoginCommand>(c => c.IsWebClient && c.TrustedDeviceToken == "previous"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthResponseDto { TrustedDeviceToken = "registered", TrustedDeviceHours = 8 });
        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<LoginCommand>(It.IsAny<LoginDto>()))
            .Returns(new LoginCommand { TrustedDeviceToken = "body" });
        var controller = new AuthController(mediator.Object, mapper.Object, Mock.Of<IDeliveryAppVersionPolicy>())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var response = await controller.Login(new LoginDto());
        var payload = Assert.IsType<AuthResponseDto>(Assert.IsType<OkObjectResult>(response.Result).Value);
        Assert.Null(payload.TrustedDeviceToken);
        var cookie = Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(context.Response.Headers.SetCookie.ToString());
        Assert.Equal(cookieName, cookie.Name.Value);
        Assert.Equal("registered", cookie.Value.Value);
        Assert.Equal(TimeSpan.FromHours(8), cookie.MaxAge);
        Assert.Equal("/", cookie.Path.Value);
        Assert.False(cookie.Domain.HasValue);
        Assert.True(cookie.HttpOnly);
        Assert.True(cookie.Secure);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, cookie.SameSite);
    }

    [Fact]
    public async Task Pos_login_is_published_only_after_successful_web_verification()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        var publisher = new Mock<IPublisher>();
        var challenge = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true }, publisher.Object)).Mfa!;
        publisher.VerifyNoOtherCalls();
        var result = await f.StaffLogin(mfa, new() { MfaId = challenge.Id, MfaCodeId = challenge.CodeId,
            MfaCode = getCode(), IsWebClient = true }, publisher.Object);
        Assert.NotEmpty(result.Token);
        publisher.Verify(x => x.Publish(new PosLoginSucceeded(1, 7, 1), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StaffMfa_RequiresAccountAndDeviceBoundCodeAndExpiresSessions()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        var beforeMfa = await f.Login(false);
        Assert.Null(await mfa.ValidateSessionAsync(1, 1, f.Jwt.GetSessionIdFromExpiredToken(beforeMfa.Token), default));
        await Assert.ThrowsAsync<BusinessException>(() => f.Refresh(beforeMfa, false, mfa));

        var first = await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = false, DeviceInstallationId = "device-a" });
        Assert.Empty(first.Token);
        Assert.Empty(first.RefreshToken);
        var pending = Assert.IsType<StaffMfaChallengeDto>(first.Mfa);
        Assert.Equal("whatsapp", pending.Channel);
        var code = getCode();
        Assert.Empty(await f.Db.WhatsAppMessages.ToListAsync());
        var verify = new LoginCommand { MfaId = pending.Id, MfaCodeId = pending.CodeId, MfaCode = code,
            DeviceInstallationId = "device-b" };
        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, verify));

        verify.DeviceInstallationId = "device-a";
        var loggedIn = await f.StaffLogin(mfa, verify);
        Assert.Equal("Deliveryman", loggedIn.User.Role);
        Assert.Equal(8, loggedIn.RecoveryCodes?.Length);
        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, verify));
        Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token), default));
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(28);
        loggedIn = await f.Refresh(loggedIn, true, mfa);
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(3);
        Assert.Null(await mfa.ValidateSessionAsync(1, 1, f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token), default));
        await Assert.ThrowsAsync<BusinessException>(() => f.Refresh(loggedIn, true, mfa));
    }

    [Fact]
    public async Task StaffMfa_RemembersOnlyAfterOtpAndRejectsUntrustedClientsAndExpiredGrants()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        var login = new LoginCommand { Password = "secret", DeviceInstallationId = "device-a", TrustDevice = true };
        var first = await f.StaffLogin(mfa, login);
        var pending = Assert.IsType<StaffMfaChallengeDto>(first.Mfa);
        Assert.Null(first.TrustedDeviceToken);
        Assert.Equal(24, pending.TrustedDeviceHours);
        var verify = new LoginCommand { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode() == "000000" ? "111111" : "000000", DeviceInstallationId = "device-a", TrustDevice = true };
        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, verify));
        using var state = System.Text.Json.JsonDocument.Parse((await f.Db.StaffMfaAccounts.SingleAsync()).StateJson);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, state.RootElement.GetProperty("TrustedDevices").ValueKind);

        verify.MfaCode = getCode();
        var registered = await f.StaffLogin(mfa, verify);
        var token = Assert.IsType<string>(registered.TrustedDeviceToken);
        Assert.DoesNotContain(token, (await f.Db.StaffMfaAccounts.SingleAsync()).StateJson);
        login.TrustedDeviceToken = token;
        login.Password = "incorrect";
        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, login));

        login.Password = "secret";
        var remembered = await f.StaffLogin(mfa, login);
        Assert.Null(remembered.Mfa);
        Assert.Null(remembered.TrustedDeviceToken);
        var user = await f.Db.Users.SingleAsync();
        var session = f.Jwt.GetSessionIdFromExpiredToken(remembered.Token)!.Value;
        var settings = await mfa.SettingsAsync(user, session, default);
        Assert.Equal(1, settings.TrustedDevicesCount);
        Assert.False(settings.CanAddEmail);
        await Assert.ThrowsAsync<BusinessException>(() => mfa.StartEmailAsync(user, session, "secret", default));
        user.DeliveryLoginBlockedAtUtc = f.Clock.UtcNow;
        await f.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, login));
        user.DeliveryLoginBlockedAtUtc = null;
        await f.Db.SaveChangesAsync();

        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
        login.DeviceInstallationId = "device-b";
        Assert.NotNull((await f.StaffLogin(mfa, login)).Mfa);
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
        login.IsWebClient = true;
        Assert.NotNull((await f.StaffLogin(mfa, login)).Mfa);

        login.IsWebClient = false;
        login.DeviceInstallationId = "device-a";
        f.Clock.UtcNow = f.Clock.UtcNow.AddHours(23);
        Assert.Null((await f.StaffLogin(mfa, login)).Mfa);
        f.Clock.UtcNow = f.Clock.UtcNow.AddHours(1);
        Assert.NotNull((await f.StaffLogin(mfa, login)).Mfa);
    }

    [Theory]
    [InlineData(UserRole.Admin, false)]
    [InlineData(UserRole.Admin, true)]
    [InlineData(UserRole.Superadmin, false)]
    [InlineData(UserRole.Superadmin, true)]
    public async Task StaffMfa_TrustedWebSessionUsesSlidingIdleDeadline(UserRole role, bool useRememberedDevice)
    {
        await using var f = await Fixture.Create(role);
        var (mfa, getCode) = await f.EnableMfa();
        var pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
        var loggedIn = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), TrustDevice = true, IsWebClient = true });
        if (useRememberedDevice)
            loggedIn = await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true,
                TrustedDeviceToken = loggedIn.TrustedDeviceToken });
        var session = f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token);
        var user = await f.Db.Users.SingleAsync();
        Assert.Equal(!useRememberedDevice, (await mfa.SettingsAsync(user, session!.Value, default)).CanAddEmail);

        for (var hour = 0; hour < 30; hour++)
        {
            f.Clock.UtcNow = f.Clock.UtcNow.AddHours(1);
            loggedIn = await f.Refresh(loggedIn, false, mfa);
            Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));
        }

        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(119);
        loggedIn = await f.Refresh(loggedIn, false, mfa);
        Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, session, default));
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
        Assert.Null(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));
        await Assert.ThrowsAsync<BusinessException>(() => f.Refresh(loggedIn, false, mfa));
    }

    [Fact]
    public async Task StaffMfa_ExistingRememberedWebSessionGetsSlidingDeadline()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        var pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
        var registered = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), TrustDevice = true, IsWebClient = true });
        var loggedIn = await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true,
            TrustedDeviceToken = registered.TrustedDeviceToken });
        var row = await f.Db.StaffMfaAccounts.SingleAsync();
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(row.StateJson)!.AsObject();
        legacy.Remove("WebSessionTrustMarker");
        row.StateJson = legacy.ToJsonString();
        await f.Db.SaveChangesAsync();

        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(119);
        var session = f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token);
        Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));
        Assert.NotEmpty((await f.Refresh(loggedIn, false, mfa)).Token);
    }

    [Fact]
    public async Task StaffMfa_TrustedWebSessionRevertsToOrdinaryDeadlineAfterTrustRevocation()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        var pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
        var loggedIn = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), TrustDevice = true, IsWebClient = true });
        var session = f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token);
        await mfa.RevokeTrustedDevicesAsync(await f.Db.Users.SingleAsync(), default);
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(31);
        Assert.Null(await mfa.ValidateSessionAsync(1, 1, session, default));
        await Assert.ThrowsAsync<BusinessException>(() => f.Refresh(loggedIn, false, mfa));
    }

    [Fact]
    public async Task StaffMfa_UntrustedWebSessionRetainsIdleAndAbsoluteDeadlines()
    {
        await using var f = await Fixture.Create(UserRole.Superadmin);
        var (mfa, getCode) = await f.EnableMfa();
        var pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
        var loggedIn = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), IsWebClient = true });
        var session = f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token);
        for (var step = 0; step < 23; step++)
        {
            f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(20);
            Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));
        }
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(20);
        Assert.Null(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));
    }

    [PostgreSqlIntegrationFact]
    public async Task StaffMfa_TrustedWebActivityAndRefreshPersistInPostgreSql()
    {
        var source = Environment.GetEnvironmentVariable("STAFF_MFA_TEST_POSTGRES");
        await using var postgres = string.IsNullOrWhiteSpace(source)
            ? new PostgreSqlBuilder("postgres:16-alpine").Build() : null;
        if (postgres is not null) await postgres.StartAsync();
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(source ?? postgres!.GetConnectionString());
        if (postgres is null && connection.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException("Staff MFA tests require an isolated local PostgreSQL server.");
        connection.Database = $"staff_mfa_test_{Guid.NewGuid():N}";
        connection.Pooling = false;
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection.ConnectionString).Options;
        await using var f = await Fixture.Create(UserRole.Superadmin, options);
        try
        {
            var (mfa, getCode) = await f.EnableMfa();
            var pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
            var loggedIn = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
                MfaCode = getCode(), TrustDevice = true, IsWebClient = true });
            var session = f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token);
            f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(119);
            await using var concurrentDb = new ApplicationDbContext(options,
                currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
            var concurrentRepository = new RefreshTokenRepository(concurrentDb, f.Clock);
            var concurrentToken = (await concurrentRepository.GetByTokenAsync(loggedIn.RefreshToken))!;
            var refreshed = await f.Refresh(loggedIn, false, mfa);
            Assert.NotEqual(loggedIn.RefreshToken, refreshed.RefreshToken);
            Assert.True((await f.Db.RefreshTokens.AsNoTracking().SingleAsync(x => x.Token == loggedIn.RefreshToken)).IsRevoked);
            concurrentToken.Revoke("127.0.0.1", f.Clock.UtcNow);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrentRepository.RotateAsync(
                concurrentToken, new RefreshToken { TenantId = 1, UserId = 1, SessionId = session,
                    Token = "concurrent", ExpiresAt = f.Clock.UtcNow.AddDays(7) }));
            Assert.False(await f.Db.RefreshTokens.AsNoTracking().AnyAsync(x => x.Token == "concurrent"));
            Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));

            f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(119);
            Assert.NotNull(await mfa.ValidateSessionAsync(1, 1, session, default));
            f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
            Assert.Null(await mfa.ValidateSessionAsync(1, 1, session, default, userActivity: true));
        }
        finally
        {
            await f.Db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task StaffMfa_RevokeAndRecoveryRemoveTrustedDevices()
    {
        await using var f = await Fixture.Create(UserRole.Superadmin);
        var (mfa, getCode) = await f.EnableMfa();
        var login = new LoginCommand { Password = "secret", IsWebClient = true };
        var pending = (await f.StaffLogin(mfa, login)).Mfa!;
        Assert.Equal(8, pending.TrustedDeviceHours);
        var registered = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), TrustDevice = true, IsWebClient = true });
        login.TrustedDeviceToken = registered.TrustedDeviceToken;
        Assert.NotNull(login.TrustedDeviceToken);
        Assert.Null((await f.StaffLogin(mfa, login)).Mfa);

        var user = await f.Db.Users.SingleAsync();
        await mfa.RevokeTrustedDevicesAsync(user, default);
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
        pending = (await f.StaffLogin(mfa, login)).Mfa!;
        Assert.NotNull(pending);
        var enrolledAgain = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), TrustDevice = true, IsWebClient = true });
        login.TrustedDeviceToken = enrolledAgain.TrustedDeviceToken;
        login.TrustDevice = true;
        login.RecoveryCode = registered.RecoveryCodes![0];
        var recovered = await f.StaffLogin(mfa, login);
        Assert.Null(recovered.Mfa);
        Assert.Null(recovered.TrustedDeviceToken);
        login.RecoveryCode = null;
        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
        Assert.NotNull((await f.StaffLogin(mfa, login)).Mfa);
    }

    [Fact]
    public async Task StaffMfa_RejectsConnectedBusinessAppAsSender()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        (await f.Db.WhatsAppBranchSettings.SingleAsync()).CoexistenceEnabled = true;
        await f.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true }));
        Assert.Empty(getCode());
    }

    [Fact]
    public async Task StaffMfa_RequiresVerifiedEmailAndLocksAfterFiveIncorrectCodes()
    {
        await using var f = await Fixture.Create(UserRole.Admin);
        var (mfa, getCode) = await f.EnableMfa();
        var pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
        Assert.Equal(new[] { "whatsapp" }, pending.Channels);
        var loggedIn = await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaCodeId = pending.CodeId,
            MfaCode = getCode(), IsWebClient = true });
        var user = await f.Db.Users.SingleAsync();
        var session = f.Jwt.GetSessionIdFromExpiredToken(loggedIn.Token)!.Value;
        var email = await mfa.StartEmailAsync(user, session, "secret", default);
        await mfa.VerifyEmailAsync(user, session, email.Id, email.CodeId!.Value, getCode(), default);
        Assert.Equal(new[] { "whatsapp", "email" }, (await mfa.SettingsAsync(user, session, default)).Channels);

        f.Clock.UtcNow = f.Clock.UtcNow.AddMinutes(1);
        pending = (await f.StaffLogin(mfa, new() { Password = "secret", IsWebClient = true })).Mfa!;
        Assert.Null(pending.CodeId);
        var requested = (await f.StaffLogin(mfa, new() { MfaId = pending.Id, MfaChannel = "email", IsWebClient = true })).Mfa!;
        var correctCode = getCode();
        var attempt = new LoginCommand { MfaId = requested.Id, MfaCodeId = requested.CodeId,
            MfaCode = correctCode == "000000" ? "111111" : "000000", IsWebClient = true };
        for (var index = 0; index < 5; index++)
            await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, attempt));
        attempt.MfaCode = correctCode;
        await Assert.ThrowsAsync<BusinessException>(() => f.StaffLogin(mfa, attempt));
    }

    [PostgreSqlIntegrationFact]
    public async Task ConcurrentPostgreSqlLogins_KeepOnlyLatestSessionInEachApplication()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var f = await Fixture.Create(UserRole.Superadmin, options);
        await f.Db.Database.ExecuteSqlRawAsync("ALTER TABLE \"user\" DROP COLUMN active_delivery_session_id");
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Scripts", "add_admin_delivery_sessions.sql"));
        await f.Db.Database.ExecuteSqlRawAsync(script);
        await f.Db.Database.ExecuteSqlRawAsync(script);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(async index =>
        {
            await using var db = new ApplicationDbContext(options,
                currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
            return (Mobile: index % 2 == 0, Auth: await f.Login(index % 2 == 0, db));
        }));
        f.Db.ChangeTracker.Clear();
        var currentMobile = new List<AuthResponseDto>();
        var currentWeb = new List<AuthResponseDto>();
        foreach (var result in results)
        {
            if (await f.IsCurrent(result.Auth))
                (result.Mobile ? currentMobile : currentWeb).Add(result.Auth);
            else
                await Assert.ThrowsAsync<SessionReplacedException>(() => f.Refresh(result.Auth, result.Mobile));
        }
        var mobile = Assert.Single(currentMobile);
        var web = Assert.Single(currentWeb);
        Assert.True(await f.IsCurrent(await f.Refresh(mobile, true)));
        Assert.True(await f.IsCurrent(await f.Refresh(web, false)));
        await f.Auth.EndSessionIfCurrentAsync(1, Guid.NewGuid());
        Assert.True(await f.IsCurrent(mobile));
        Assert.True(await f.IsCurrent(web));
    }

    [Theory]
    [InlineData(UserRole.Admin, true)]
    [InlineData(UserRole.Admin, false)]
    [InlineData(UserRole.Superadmin, true)]
    [InlineData(UserRole.Superadmin, false)]
    public async Task LoginAndRefresh_KeepOneIndependentSessionPerApplication(UserRole role, bool mobileFirst)
    {
        await using var f = await Fixture.Create(role);
        var first = await f.Login(mobileFirst);
        await f.AddWorkSession();
        var second = await f.Login(!mobileFirst);
        var mobile = mobileFirst ? first : second;
        var web = mobileFirst ? second : first;

        Assert.True(await f.IsCurrent(mobile));
        Assert.True(await f.IsCurrent(web));
        Assert.NotEqual(f.Jwt.GetSessionIdFromExpiredToken(mobile.Token), f.Jwt.GetSessionIdFromExpiredToken(web.Token));
        if (mobileFirst)
        {
            Assert.Equal(DeliveryWorkSessionStatus.Active, (await f.Db.DeliveryWorkSessions.SingleAsync()).Status);
            Assert.Single(f.Db.UserDeviceTokens);
        }
        Assert.Equal("Deliveryman", mobile.User.Role);
        Assert.Equal(role.ToString(), web.User.Role);
        Assert.False(await f.Auth.IsSessionCurrentAsync(1, f.Jwt.GetSessionIdFromExpiredToken(mobile.Token), role.ToString()));
        Assert.False(await f.Auth.IsSessionCurrentAsync(1, f.Jwt.GetSessionIdFromExpiredToken(web.Token), "Deliveryman"));

        var mobileRefreshed = await f.Refresh(mobile, true);
        var webRefreshed = await f.Refresh(web, false);
        Assert.True(await f.IsCurrent(mobileRefreshed));
        Assert.True(await f.IsCurrent(webRefreshed));
        Assert.Equal(f.Jwt.GetSessionIdFromExpiredToken(mobile.Token), f.Jwt.GetSessionIdFromExpiredToken(mobileRefreshed.Token));

        var replacement = await f.Login(mobileFirst);
        Assert.False(await f.IsCurrent(first));
        Assert.True(await f.IsCurrent(second));
        Assert.True(await f.IsCurrent(replacement));
        await Assert.ThrowsAsync<SessionReplacedException>(() => f.Refresh(
            mobileFirst ? mobileRefreshed : webRefreshed, mobileFirst));
        Assert.True(await f.IsCurrent(await f.Refresh(mobileFirst ? webRefreshed : mobileRefreshed, !mobileFirst)));
    }

    [Theory]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Deliveryman)]
    public async Task OtherRoles_KeepGlobalExclusivity(UserRole role)
    {
        await using var f = await Fixture.Create(role);
        var mobile = await f.Login(true);
        var web = await f.Login(false);
        Assert.False(await f.IsCurrent(mobile));
        Assert.True(await f.IsCurrent(web));
        await Assert.ThrowsAsync<SessionReplacedException>(() => f.Refresh(mobile, true));
        Assert.Null((await f.Db.Users.SingleAsync()).ActiveDeliverySessionId);
    }

    [Theory]
    [InlineData(UserRole.Admin, true)]
    [InlineData(UserRole.Admin, false)]
    [InlineData(UserRole.Superadmin, true)]
    [InlineData(UserRole.Superadmin, false)]
    public async Task Logout_OnlyEndsItsApplicationAndWebKeepsPendingDelivery(UserRole role, bool logoutMobile)
    {
        await using var f = await Fixture.Create(role);
        var mobile = await f.Login(true);
        var web = await f.Login(false);
        await f.AddWorkSession();
        f.Db.Orders.Add(new Order { Id = 1, BranchId = 7, TakenById = 1, DeliveryManId = 1,
            Type = OrderType.Delivery, Status = logoutMobile ? OrderStatus.Delivered : OrderStatus.OnTheWay });
        await f.Db.SaveChangesAsync();

        Assert.True(await f.Logout(logoutMobile ? mobile : web));
        Assert.False(await f.IsCurrent(logoutMobile ? mobile : web));
        Assert.True(await f.IsCurrent(logoutMobile ? web : mobile));
        Assert.Equal(logoutMobile ? DeliveryWorkSessionStatus.Closed : DeliveryWorkSessionStatus.Active,
            (await f.Db.DeliveryWorkSessions.SingleAsync()).Status);
        if (!logoutMobile) Assert.Single(f.Db.UserDeviceTokens);
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Superadmin)]
    public async Task MobileLogout_RejectsPendingDeliveriesWithoutEndingEitherSession(UserRole role)
    {
        await using var f = await Fixture.Create(role);
        var web = await f.Login(false);
        var mobile = await f.Login(true);
        await f.AddWorkSession();
        f.Db.Orders.Add(new Order { Id = 1, BranchId = 7, TakenById = 1, DeliveryManId = 1,
            Type = OrderType.Delivery, Status = OrderStatus.OnTheWay });
        await f.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<BusinessException>(() => f.Logout(mobile));
        Assert.True(await f.IsCurrent(web));
        Assert.True(await f.IsCurrent(mobile));
        Assert.Equal(DeliveryWorkSessionStatus.Active, (await f.Db.DeliveryWorkSessions.SingleAsync()).Status);
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Superadmin)]
    public async Task ReplacedLogoutAndCrossApplicationTokens_CannotCloseCurrentSessions(UserRole role)
    {
        await using var f = await Fixture.Create(role);
        var oldMobile = await f.Login(true);
        var web = await f.Login(false);
        var mobile = await f.Login(true);
        await f.AddWorkSession();

        Assert.True(await f.Logout(oldMobile));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Logout(web, mobile.RefreshToken));
        await Assert.ThrowsAsync<SessionReplacedException>(() => f.Refresh(mobile, false));
        Assert.Equal(role.ToString(), (await f.Refresh(web, true)).User.Role);
        await Assert.ThrowsAsync<SessionReplacedException>(() => f.Refresh(withRefresh(mobile.RefreshToken), false));
        Assert.True(await f.IsCurrent(web));
        Assert.True(await f.IsCurrent(mobile));
        Assert.Equal(DeliveryWorkSessionStatus.Active, (await f.Db.DeliveryWorkSessions.SingleAsync()).Status);

        AuthResponseDto withRefresh(string token) => new() { Token = web.Token, RefreshToken = token };
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Superadmin)]
    public async Task Reactivation_CannotRestoreEitherOldSession(UserRole role)
    {
        await using var f = await Fixture.Create(role);
        var web = await f.Login(false);
        var mobile = await f.Login(true);
        var users = new UserRepository(f.Db);
        var toggle = new ToggleStatusHandler(users, Mock.Of<IMapper>());
        await toggle.Handle(new ToggleStatusCommand(1), default);
        await toggle.Handle(new ToggleStatusCommand(1), default);
        Assert.False(await f.IsCurrent(web));
        Assert.False(await f.IsCurrent(mobile));
        web = await f.Login(false);
        mobile = await f.Login(true);
        await users.DeleteAsync(1);
        await toggle.Handle(new ToggleStatusCommand(1), default);
        Assert.False(await f.IsCurrent(web));
        Assert.False(await f.IsCurrent(mobile));
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Superadmin)]
    public async Task DeliveryOperations_ValidateMobileSessionAndCurrentPermissions(UserRole role)
    {
        await using var f = await Fixture.Create(role);
        var web = await f.Login(false);
        var mobile = await f.Login(true);
        var actor = f.Actor(mobile);
        await DeliveryRouteScope.EnsureCurrentSessionAsync(f.Db, actor, default);
        await f.Operations(actor).ContextAsync(default);
        var owner = await f.Db.Users.SingleAsync();
        owner.DeliveryAppEnabled = false;
        await f.Db.SaveChangesAsync();
        Assert.False(await f.IsCurrent(mobile));
        Assert.True(await f.IsCurrent(web));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Operations(actor).ContextAsync(default));
        owner.DeliveryAppEnabled = true;
        await f.Db.SaveChangesAsync();
        await f.Login(true);
        await Assert.ThrowsAsync<SessionReplacedException>(() => DeliveryRouteScope.EnsureCurrentSessionAsync(f.Db, actor, default));
        await Assert.ThrowsAsync<SessionReplacedException>(() => f.Operations(actor).ContextAsync(default));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public ApplicationDbContext Db { get; }
        public AuthRepository Auth { get; }
        public JwtService Jwt { get; }
        private readonly RefreshTokenRepository _refresh;
        private readonly IMapper _mapper;
        private readonly FakeClock _clock = new(DateTime.UtcNow);
        public FakeClock Clock => _clock;
        private readonly IDeliveryAppVersionPolicy _policy = Mock.Of<IDeliveryAppVersionPolicy>();

        private Fixture(UserRole role, DbContextOptions<ApplicationDbContext>? options = null)
        {
            Db = new ApplicationDbContext(options ?? new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
                currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
            var password = new Mock<IPasswordService>();
            password.Setup(x => x.VerifyPassword("secret", "hash")).Returns(true);
            Auth = new AuthRepository(Db, password.Object);
            _refresh = new RefreshTokenRepository(Db, _clock);
            Jwt = new JwtService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = new string('s', 64),
                ["JwtSettings:Issuer"] = "session-tests", ["JwtSettings:Audience"] = "session-tests",
            }).Build(), _clock);
            var mapper = new Mock<IMapper>();
            mapper.Setup(x => x.Map<UserInfoDto>(It.IsAny<User>())).Returns((User u) =>
                new UserInfoDto { Id = u.Id, Role = u.Role.ToString()! });
            _mapper = mapper.Object;
            var tenant = new Tenant { Id = 1, PublicId = Guid.NewGuid(), Name = "Test", Slug = "test",
                IsActive = true, Status = TenantStatus.Active, AccessVersion = 1 };
            var branch = new Branch { Id = 7, TenantId = 1, Tenant = tenant, Name = "Centro", Address = "Centro" };
            Db.Users.Add(new User { Id = 1, TenantId = 1, Tenant = tenant, BranchId = 7, Branch = branch,
                Role = role, DeliveryAppEnabled = true, WebAccessEnabled = true, Name = "Test",
                Email = "test@example.com", Phone = "3000000000", PasswordHash = "hash" });
        }

        public static async Task<Fixture> Create(UserRole role, DbContextOptions<ApplicationDbContext>? options = null)
        {
            var f = new Fixture(role, options);
            if (options is not null) await f.Db.Database.EnsureCreatedAsync();
            await f.Db.SaveChangesAsync();
            return f;
        }

        public Task<AuthResponseDto> Login(bool mobile, ApplicationDbContext? db = null) => new LoginHandler(
            db is null ? Auth : new AuthRepository(db, PasswordService()),
            db is null ? _refresh : new RefreshTokenRepository(db, _clock), Jwt, _mapper, _clock, db ?? Db, _policy)
            .Handle(new LoginCommand { Email = "test@example.com", Password = "secret", IsWebClient = !mobile,
                DeviceInstallationId = mobile ? Guid.NewGuid().ToString() : null,
                DeliveryAppVersion = mobile ? new DeliveryAppClientVersion("1.2.5", 11, "com.senorarroz.delivery_app") : null }, default);

        private static IPasswordService PasswordService()
        {
            var password = new Mock<IPasswordService>();
            password.Setup(x => x.VerifyPassword("secret", "hash")).Returns(true);
            return password.Object;
        }

        public Task<AuthResponseDto> Refresh(AuthResponseDto auth, bool mobile, StaffMfaService? mfa = null) =>
            new RefreshTokenHandler(Auth, _refresh, Jwt, _mapper, _clock, _policy, mfa).Handle(new RefreshTokenCommand
            { Token = auth.Token, RefreshToken = auth.RefreshToken, IsWebClient = !mobile }, default);

        public Task<AuthResponseDto> StaffLogin(StaffMfaService mfa, LoginCommand request, IPublisher? publisher = null)
        {
            request.Email = "test@example.com";
            request.SupportsMfa = true;
            return new LoginHandler(Auth, _refresh, Jwt, _mapper, _clock, Db, _policy, mfa, publisher).Handle(request, default);
        }

        public async Task<(StaffMfaService Service, Func<string> GetCode)> EnableMfa()
        {
            const string senderToken = "fixture";
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StaffMfa:Enabled"] = "true", ["StaffMfa:Accounts:1:1"] = "+12025550123",
                ["StaffMfa:HmacSecret"] = new string('s', 64), ["StaffMfa:SenderBranchId"] = "7",
                ["StaffMfa:SenderNumberId"] = "sender", ["StaffMfa:WhatsAppTemplate"] = "fixture_login",
                ["StaffMfa:SenderTokenSha256"] = Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(senderToken)))
            }).Build();
            Db.WhatsAppBranchSettings.Add(new WhatsAppBranchSetting { TenantId = 1, BranchId = 7,
                PhoneNumberId = "sender", AccessToken = senderToken, IsActive = true, IsVerified = true });
            await Db.SaveChangesAsync();
            var code = "";
            var whatsApp = new Mock<IWhatsAppCloudClient>();
            whatsApp.Setup(x => x.SendAuthenticationTemplateMessageAsync("sender", senderToken, "12025550123",
                    "fixture_login", "es_CO", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string _, string _, string _, string _, string _, string otp, CancellationToken _) => code = otp)
                .ReturnsAsync(new WhatsAppCloudSendResult(true, "fixture-message", null));
            var mail = new Mock<IStaffMfaEmailSender>();
            mail.Setup(x => x.SendCodeAsync("test@example.com", It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Callback((string _, string otp, Guid _, CancellationToken _) => code = otp)
                .ReturnsAsync(true);
            return (new(Db, config, TestTenantContext.Default, whatsApp.Object, mail.Object, Auth, _clock,
                NullLogger<StaffMfaService>.Instance), () => code);
        }

        public Task<bool> IsCurrent(AuthResponseDto auth) => Auth.IsSessionCurrentAsync(1,
            Jwt.GetSessionIdFromExpiredToken(auth.Token), Jwt.GetRoleFromExpiredToken(auth.Token)!);

        public ICurrentUser Actor(AuthResponseDto auth)
        {
            var actor = new Mock<ICurrentUser>();
            actor.SetupGet(x => x.Id).Returns(1);
            actor.SetupGet(x => x.TenantId).Returns(1);
            actor.SetupGet(x => x.BranchId).Returns(7);
            actor.SetupGet(x => x.Role).Returns(Jwt.GetRoleFromExpiredToken(auth.Token)!);
            actor.SetupGet(x => x.SessionId).Returns(Jwt.GetSessionIdFromExpiredToken(auth.Token));
            return actor.Object;
        }

        public DeliveryOperationsService Operations(ICurrentUser actor)
        {
            var routeLock = new Mock<IDeliveryAutoCompletionRouteLock>();
            routeLock.Setup(x => x.ExecuteDriverAsync(It.IsAny<int>(), It.IsAny<Func<CancellationToken, Task>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((int _, Func<CancellationToken, Task> action, CancellationToken ct) => action(ct));
            return new(Db, actor, _clock, Mock.Of<ISender>(), _mapper, routeLock.Object);
        }

        public Task<bool> Logout(AuthResponseDto auth, string? refreshToken = null)
        {
            var actor = Actor(auth);
            return new LogoutHandler(_refresh, Auth, _clock, Db, Operations(actor), actor)
                .Handle(new LogoutCommand { RefreshToken = refreshToken ?? auth.RefreshToken }, default);
        }

        public async Task AddWorkSession()
        {
            Db.DeliveryWorkSessions.Add(new DeliveryWorkSession { DeliverymanId = 1, BranchId = 7,
                DeviceInstallationId = "device", StartedAt = _clock.UtcNow, AutoCloseAt = _clock.UtcNow.AddHours(8),
                LastCommunicationAt = _clock.UtcNow, Status = DeliveryWorkSessionStatus.Active });
            Db.UserDeviceTokens.Add(new UserDeviceToken { UserId = 1, Token = "fcm" });
            await Db.SaveChangesAsync();
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
