using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Auth.Commands;
using SenorArroz.Application.Features.Auth.DTOs;
using SenorArroz.Application.Features.Deliverymen.Commands;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Domain.Interfaces.Services;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;

namespace SenorArroz.Tests;

public class ExclusiveDeliverySessionTests
{
    [Fact]
    public async Task Login_FullSettlementDeniesDeliveryAccessAcrossDays()
    {
        await using var db = CreateDb();
        var now = new DateTime(2026, 7, 23, 15, 0, 0, DateTimeKind.Utc);
        var loginUser = new User
        {
            Id = 6, BranchId = 7, Role = UserRole.Deliveryman, Active = true,
            Name = "Domiciliario", Email = "domiciliario@test.example", PasswordHash = "hash",
            DeliveryLoginBlockedAtUtc = now.AddDays(-1)
        };
        AttachTenant(loginUser);
        db.Users.Add(loginUser);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(loginUser.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(loginUser);
        auth.Setup(x => x.ValidatePasswordAsync(loginUser, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var tokens = new Mock<IRefreshTokenRepository>();
        var handler = new LoginHandler(auth.Object, tokens.Object, Mock.Of<IJwtService>(),
            Mock.Of<IMapper>(), new FakeClock(now), db, Mock.Of<IDeliveryAppVersionPolicy>());

        var error = await Assert.ThrowsAsync<BusinessException>(() => handler.Handle(new LoginCommand
        {
            Email = loginUser.Email, Password = "secret", DeviceInstallationId = "device-b"
        }, default));

        Assert.Contains("Pide a caja", error.Message);
        Assert.Null((await db.Users.SingleAsync()).ActiveSessionId);
        tokens.Verify(x => x.AddAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Login_Deliveryman_ReplacesSessionAndClosesPreviousWorkSession()
    {
        await using var db = CreateDb();
        var now = new DateTime(2026, 7, 23, 15, 0, 0, DateTimeKind.Utc);
        var branch = new Branch { Id = 7, Name = "Centro", Address = "Sucursal" };
        db.Branches.Add(branch);
        db.Users.Add(new User
        {
            Id = 1,
            BranchId = 7,
            Role = UserRole.Deliveryman,
            Name = "Domiciliario",
            Email = "domiciliario@example.com",
            Phone = "3000000000",
            PasswordHash = "hash",
            Active = true,
        });
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device-a",
            DevicePlatform = "android",
            StartedAt = now.AddHours(-1),
            AutoCloseAt = now.AddHours(6),
            LastCommunicationAt = now.AddMinutes(-1),
            Status = DeliveryWorkSessionStatus.Active,
        });
        await db.SaveChangesAsync();

        var loginUser = new User
        {
            Id = 1,
            BranchId = 7,
            Role = UserRole.Deliveryman,
            Name = "Domiciliario",
            Email = "domiciliario@example.com",
            Phone = "3000000000",
            PasswordHash = "hash",
            Active = true,
        };
        AttachTenant(loginUser);
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(loginUser.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(loginUser);
        auth.Setup(x => x.ValidatePasswordAsync(loginUser, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        RefreshToken? createdRefreshToken = null;
        var refreshTokens = new Mock<IRefreshTokenRepository>();
        refreshTokens
            .Setup(x => x.AddAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()))
            .Callback<RefreshToken, CancellationToken>((token, _) => createdRefreshToken = token)
            .Returns(Task.CompletedTask);

        var jwt = new Mock<IJwtService>();
        jwt.Setup(x => x.GenerateAccessToken(
                loginUser,
                It.IsAny<Guid?>(),
                "device-b"))
            .Returns("access-token");
        jwt.Setup(x => x.GenerateRefreshToken()).Returns("refresh-token");

        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<UserInfoDto>(loginUser)).Returns(new UserInfoDto
        {
            Id = loginUser.Id,
            Name = loginUser.Name,
            Email = loginUser.Email,
        });

        var handler = new LoginHandler(
            auth.Object,
            refreshTokens.Object,
            jwt.Object,
            mapper.Object,
            new FakeClock(now),
            db,
            Mock.Of<IDeliveryAppVersionPolicy>());

        var result = await handler.Handle(new LoginCommand
        {
            Email = loginUser.Email,
            Password = "secret",
            DeviceInstallationId = "device-b",
            IpAddress = "127.0.0.1",
            DeliveryAppVersion = new DeliveryAppClientVersion(
                "1.2.5",
                11,
                "com.senorarroz.delivery_app"),
        }, default);

        var persistedUser = await db.Users.SingleAsync();
        var previousWorkSession = await db.DeliveryWorkSessions.SingleAsync();
        Assert.NotNull(persistedUser.ActiveSessionId);
        Assert.Equal(persistedUser.ActiveSessionId, createdRefreshToken?.SessionId);
        Assert.Equal(DeliveryWorkSessionStatus.Closed, previousWorkSession.Status);
        Assert.Equal(DeliveryWorkSessionEndReason.UserChange, previousWorkSession.EndReason);
        Assert.Equal("access-token", result.Token);
        refreshTokens.Verify(
            x => x.RevokeAllByUserIdAsync(
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Refresh_ReplacedDeliverySession_IsRejected()
    {
        var oldSessionId = Guid.NewGuid();
        var currentSessionId = Guid.NewGuid();
        var now = new DateTime(2026, 7, 23, 15, 0, 0, DateTimeKind.Utc);
        var refreshToken = new RefreshToken
        {
            TenantId = 1,
            UserId = 1,
            SessionId = oldSessionId,
            Token = "old-refresh",
            ExpiresAt = now.AddDays(1),
        };

        var refreshTokens = new Mock<IRefreshTokenRepository>();
        refreshTokens.Setup(x => x.GetByTokenAsync("old-refresh", It.IsAny<CancellationToken>()))
            .ReturnsAsync(refreshToken);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(x => x.GetUserIdFromExpiredToken("old-access")).Returns(1);
        jwt.Setup(x => x.GetTenantIdFromExpiredToken("old-access")).Returns(1);
        jwt.Setup(x => x.GetSessionIdFromExpiredToken("old-access")).Returns(oldSessionId);
        jwt.Setup(x => x.GetDeviceInstallationIdFromExpiredToken("old-access")).Returns("device-a");
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByIdWithBranchAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AttachTenant(new User
            {
                Id = 1,
                Role = UserRole.Deliveryman,
                ActiveSessionId = currentSessionId,
                Active = true,
            }));

        var handler = new RefreshTokenHandler(
            auth.Object,
            refreshTokens.Object,
            jwt.Object,
            Mock.Of<IMapper>(),
            new FakeClock(now),
            Mock.Of<IDeliveryAppVersionPolicy>());

        await Assert.ThrowsAsync<SessionReplacedException>(() => handler.Handle(
            new RefreshTokenCommand
            {
                Token = "old-access",
                RefreshToken = "old-refresh",
                IpAddress = "127.0.0.1",
            },
            default));
        refreshTokens.Verify(
            x => x.UpdateAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Login_IncompatibleDeliveryApp_HasNoSessionSideEffects()
    {
        await using var db = CreateDb();
        var user = new User
        {
            Id = 1,
            BranchId = 7,
            Role = UserRole.Deliveryman,
            Name = "Domiciliario",
            Email = "delivery@example.com",
            Phone = "3000000000",
            PasswordHash = "hash",
            Active = true,
        };
        AttachTenant(user);
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(user.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        auth.Setup(x => x.ValidatePasswordAsync(user, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var policy = new Mock<IDeliveryAppVersionPolicy>();
        policy.Setup(x => x.EnsureCompatible(It.IsAny<DeliveryAppClientVersion?>()))
            .Throws(new DeliveryAppUpdateRequiredException("1.2.5", 11, "play"));
        var refreshTokens = new Mock<IRefreshTokenRepository>();
        var handler = new LoginHandler(
            auth.Object,
            refreshTokens.Object,
            Mock.Of<IJwtService>(),
            Mock.Of<IMapper>(),
            new FakeClock(DateTime.UtcNow),
            db,
            policy.Object);

        await Assert.ThrowsAsync<DeliveryAppUpdateRequiredException>(() => handler.Handle(
            new LoginCommand
            {
                Email = user.Email,
                Password = "secret",
                DeliveryAppVersion = new DeliveryAppClientVersion(
                    "1.2.4",
                    11,
                    "com.senorarroz.delivery_app"),
            },
            default));

        Assert.Null((await db.Users.SingleAsync()).ActiveSessionId);
        refreshTokens.Verify(
            x => x.AddAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Superadmin)]
    [InlineData(UserRole.Cashier)]
    [InlineData(UserRole.Kitchen)]
    public async Task Login_NonDeliveryRoles_DoNotRequireFlutterHeaders(UserRole role)
    {
        await using var db = CreateDb();
        var user = new User
        {
            Id = 1,
            BranchId = 7,
            Role = role,
            Name = "Usuario",
            Email = $"{role}@example.com",
            Phone = "3000000000",
            PasswordHash = "hash",
            Active = true,
        };
        AttachTenant(user);
        db.Branches.Add(new Branch { Id = 7, Name = "Centro", Address = "Sucursal" });
        db.Users.Add(new User
        {
            Id = user.Id, BranchId = 7, Role = role, Name = user.Name,
            Email = user.Email, Phone = user.Phone, PasswordHash = "hash", Active = true,
        });
        await db.SaveChangesAsync();
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(user.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        auth.Setup(x => x.ValidatePasswordAsync(user, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var refreshTokens = new Mock<IRefreshTokenRepository>();
        refreshTokens.Setup(x => x.RevokeAllByUserIdAsync(
                user.Id,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        refreshTokens.Setup(x => x.AddAsync(
                It.IsAny<RefreshToken>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(x => x.GenerateAccessToken(user, It.Is<Guid?>(id => id.HasValue), null)).Returns("access");
        jwt.Setup(x => x.GenerateRefreshToken()).Returns("refresh");
        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<UserInfoDto>(user)).Returns(new UserInfoDto());
        var policy = new Mock<IDeliveryAppVersionPolicy>();
        var handler = new LoginHandler(
            auth.Object,
            refreshTokens.Object,
            jwt.Object,
            mapper.Object,
            new FakeClock(DateTime.UtcNow),
            db,
            policy.Object);

        var result = await handler.Handle(new LoginCommand
        {
            Email = user.Email,
            Password = "secret",
            IpAddress = "127.0.0.1",
        }, default);

        Assert.Equal("access", result.Token);
        policy.Verify(
            x => x.EnsureCompatible(It.IsAny<DeliveryAppClientVersion?>()),
            Times.Never);
    }

    [Fact]
    public async Task Refresh_IncompatibleDeliveryApp_DoesNotRevokeToken()
    {
        var now = DateTime.UtcNow;
        var sessionId = Guid.NewGuid();
        var refreshToken = new RefreshToken
        {
            TenantId = 1,
            UserId = 1,
            SessionId = sessionId,
            Token = "refresh",
            ExpiresAt = now.AddDays(1),
        };
        var refreshTokens = new Mock<IRefreshTokenRepository>();
        refreshTokens.Setup(x => x.GetByTokenAsync("refresh", It.IsAny<CancellationToken>()))
            .ReturnsAsync(refreshToken);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(x => x.GetUserIdFromExpiredToken("access")).Returns(1);
        jwt.Setup(x => x.GetTenantIdFromExpiredToken("access")).Returns(1);
        jwt.Setup(x => x.GetSessionIdFromExpiredToken("access")).Returns(sessionId);
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByIdWithBranchAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AttachTenant(new User
            {
                Id = 1,
                Role = UserRole.Deliveryman,
                ActiveSessionId = sessionId,
                Active = true,
            }));
        var policy = new Mock<IDeliveryAppVersionPolicy>();
        policy.Setup(x => x.EnsureCompatible(It.IsAny<DeliveryAppClientVersion?>()))
            .Throws(new DeliveryAppUpdateRequiredException("1.2.5", 11, "play"));
        var handler = new RefreshTokenHandler(
            auth.Object,
            refreshTokens.Object,
            jwt.Object,
            Mock.Of<IMapper>(),
            new FakeClock(now),
            policy.Object);

        await Assert.ThrowsAsync<DeliveryAppUpdateRequiredException>(() => handler.Handle(
            new RefreshTokenCommand
            {
                Token = "access",
                RefreshToken = "refresh",
                DeliveryAppVersion = new DeliveryAppClientVersion(
                    "1.2.4",
                    11,
                    "com.senorarroz.delivery_app"),
            },
            default));

        Assert.Null(refreshToken.RevokedAt);
        refreshTokens.Verify(
            x => x.UpdateAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EndSession_OldDeviceCannotClearCurrentSession()
    {
        await using var db = CreateDb();
        var currentSessionId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = 1,
            BranchId = 7,
            Role = UserRole.Deliveryman,
            Name = "Domiciliario",
            Email = "domiciliario@example.com",
            Phone = "3000000000",
            PasswordHash = "hash",
            Active = true,
            ActiveSessionId = currentSessionId,
        });
        await db.SaveChangesAsync();
        var repository = new AuthRepository(db, Mock.Of<IPasswordService>());

        Assert.True(await repository.IsSessionCurrentAsync(1, currentSessionId));
        Assert.False(await repository.IsSessionCurrentAsync(1, Guid.NewGuid()));

        await repository.EndSessionIfCurrentAsync(1, Guid.NewGuid());
        Assert.Equal(currentSessionId, (await db.Users.SingleAsync()).ActiveSessionId);

        await repository.EndSessionIfCurrentAsync(1, currentSessionId);
        Assert.Null((await db.Users.SingleAsync()).ActiveSessionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseWorkSession_OldDeviceOrAuthSessionCannotCloseCurrentSession(bool sameDevice)
    {
        await using var db = CreateDb();
        var now = new DateTime(2026, 7, 23, 15, 0, 0, DateTimeKind.Utc);
        db.DeliveryWorkSessions.Add(new DeliveryWorkSession
        {
            Id = 10,
            DeliverymanId = 1,
            BranchId = 7,
            DeviceInstallationId = "device-b",
            DevicePlatform = "android",
            StartedAt = now.AddMinutes(-30),
            AutoCloseAt = now.AddHours(6),
            LastCommunicationAt = now,
            Status = DeliveryWorkSessionStatus.Active,
        });
        if (sameDevice) db.Users.Add(new User { Id = 1, BranchId = 7, Name = "Driver", Email = "driver@local.test",
            ActiveSessionId = Guid.NewGuid() });
        await db.SaveChangesAsync();
        var currentUser = new Mock<ICurrentUser>();
        currentUser.SetupGet(x => x.Id).Returns(1);
        currentUser.SetupGet(x => x.DeviceInstallationId).Returns(sameDevice ? "device-b" : "device-a");
        if (sameDevice) currentUser.SetupGet(x => x.SessionId).Returns(Guid.NewGuid());
        var handler = new CloseMyDeliveryWorkSessionHandler(
            db,
            currentUser.Object,
            new FakeClock(now), new SenorArroz.Application.Common.Services.DeliveryOperationsService(db,
                currentUser.Object, new FakeClock(now), Mock.Of<MediatR.ISender>(), Mock.Of<IMapper>(),
                new SenorArroz.Infrastructure.Services.PostgresDeliveryAutoCompletionRouteLock(db)));

        if (sameDevice) await Assert.ThrowsAsync<SessionReplacedException>(() => handler.Handle(new CloseMyDeliveryWorkSessionCommand(), default));
        else await handler.Handle(new CloseMyDeliveryWorkSessionCommand(), default);

        Assert.Equal(
            DeliveryWorkSessionStatus.Active,
            (await db.DeliveryWorkSessions.SingleAsync()).Status);
    }


    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Superadmin)]
    [InlineData(UserRole.Cashier)]
    public async Task Login_DeliveryEnabledStaff_UsesDeliveryRoleWithoutMutatingPrimaryRole(UserRole role)
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch { Id = 7, Name = "Centro", Address = "Sucursal" });
        db.Users.Add(new User
        {
            Id = 31, BranchId = 7, Role = role, DeliveryAppEnabled = true,
            Name = "Relevo", Email = "relevo@example.com", Phone = "3000000000",
            PasswordHash = "hash", Active = true,
        });
        await db.SaveChangesAsync();

        var loginUser = AttachTenant(new User
        {
            Id = 31, BranchId = 7, Role = role, DeliveryAppEnabled = true,
            Name = "Relevo", Email = "relevo@example.com", Phone = "3000000000",
            PasswordHash = "hash", Active = true,
        });
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(loginUser.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(loginUser);
        auth.Setup(x => x.ValidatePasswordAsync(loginUser, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        RefreshToken? created = null;
        var refresh = new Mock<IRefreshTokenRepository>();
        refresh.Setup(x => x.RevokeAllByUserIdAsync(
            31, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        refresh.Setup(x => x.AddAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()))
            .Callback<RefreshToken, CancellationToken>((token, _) => created = token)
            .Returns(Task.CompletedTask);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(x => x.GenerateAccessToken(
                loginUser, It.Is<Guid?>(id => id.HasValue), "device-a", "Deliveryman"))
            .Returns("mobile-token");
        jwt.Setup(x => x.GenerateRefreshToken()).Returns("refresh");
        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<UserInfoDto>(loginUser))
            .Returns(new UserInfoDto { Id = 31, Role = role.ToString() });
        var policy = new Mock<IDeliveryAppVersionPolicy>();
        var handler = new LoginHandler(auth.Object, refresh.Object, jwt.Object,
            mapper.Object, new FakeClock(DateTime.UtcNow), db, policy.Object);

        var result = await handler.Handle(new LoginCommand
        {
            Email = loginUser.Email, Password = "secret", DeviceInstallationId = "device-a",
            DeliveryAppVersion = new DeliveryAppClientVersion(
                "1.2.5", 11, "com.senorarroz.delivery_app"),
        }, default);

        Assert.Equal("mobile-token", result.Token);
        Assert.Equal("Deliveryman", result.User.Role);
        Assert.Equal(role, (await db.Users.SingleAsync()).Role);
        Assert.True((await db.Users.SingleAsync()).DeliveryAppEnabled);
        Assert.NotNull(created?.SessionId);
        Assert.Equal(SenorArroz.Domain.Helpers.UserSessionRules.GetSessionId(await db.Users.SingleAsync(), true), created!.SessionId);
        refresh.Verify(x => x.RevokeAllByUserIdAsync(
            31, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        policy.Verify(x => x.EnsureCompatible(It.IsAny<DeliveryAppClientVersion?>()), Times.Once);
    }

    [Fact]
    public async Task Login_StaffWithoutDeliveryPermission_DoesNotStartMobileSession()
    {
        await using var db = CreateDb();
        var user = AttachTenant(new User
        {
            Id = 55, BranchId = 7, Role = UserRole.Cashier,
            Name = "Cajero", Email = "cajero@example.com", Active = true,
        });
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(user.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        auth.Setup(x => x.ValidatePasswordAsync(user, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var refresh = new Mock<IRefreshTokenRepository>();
        var handler = new LoginHandler(auth.Object, refresh.Object, Mock.Of<IJwtService>(),
            Mock.Of<IMapper>(), new FakeClock(DateTime.UtcNow), db,
            Mock.Of<IDeliveryAppVersionPolicy>());

        await Assert.ThrowsAsync<BusinessException>(() => handler.Handle(
            new LoginCommand
            {
                Email = user.Email, Password = "secret", DeviceInstallationId = "device-a",
                DeliveryAppVersion = new DeliveryAppClientVersion(
                    "1.2.5", 11, "com.senorarroz.delivery_app"),
            }, default));
        refresh.Verify(x => x.RevokeAllByUserIdAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        refresh.Verify(x => x.AddAsync(
            It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Login_WebAfterDeliveryApp_ReplacesSessionAndKeepsCashierRole()
    {
        await using var db = CreateDb();
        var previousSession = Guid.NewGuid();
        db.Branches.Add(new Branch { Id = 7, Name = "Centro", Address = "Sucursal" });
        db.Users.Add(new User
        {
            Id = 30, BranchId = 7, Role = UserRole.Cashier, DeliveryAppEnabled = true,
            Name = "Cajero", Email = "cajero@example.com", Phone = "3000000000",
            PasswordHash = "hash", Active = true, ActiveSessionId = previousSession,
        });
        await db.SaveChangesAsync();
        var user = AttachTenant(new User
        {
            Id = 30, BranchId = 7, Role = UserRole.Cashier, DeliveryAppEnabled = true,
            Name = "Cajero", Email = "cajero@example.com", Active = true,
        });
        var auth = new Mock<IAuthRepository>();
        auth.Setup(x => x.GetUserByEmailAsync(user.Email, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        auth.Setup(x => x.ValidatePasswordAsync(user, "secret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var refresh = new Mock<IRefreshTokenRepository>();
        refresh.Setup(x => x.RevokeAllByUserIdAsync(
            30, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        refresh.Setup(x => x.AddAsync(It.IsAny<RefreshToken>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var jwt = new Mock<IJwtService>();
        jwt.Setup(x => x.GenerateAccessToken(user, It.Is<Guid?>(id => id.HasValue), null))
            .Returns("web-token");
        jwt.Setup(x => x.GenerateRefreshToken()).Returns("refresh");
        var mapper = new Mock<IMapper>();
        mapper.Setup(x => x.Map<UserInfoDto>(user))
            .Returns(new UserInfoDto { Role = "Cashier" });
        var handler = new LoginHandler(auth.Object, refresh.Object, jwt.Object,
            mapper.Object, new FakeClock(DateTime.UtcNow), db,
            Mock.Of<IDeliveryAppVersionPolicy>());

        var result = await handler.Handle(new LoginCommand
        {
            Email = user.Email, Password = "secret", IsWebClient = true
        }, default);

        Assert.Equal("web-token", result.Token);
        Assert.Equal("Cashier", result.User.Role);
        Assert.NotEqual(previousSession, (await db.Users.SingleAsync()).ActiveSessionId);
    }

    [Fact]
    public async Task DeliveryScopedSession_RequiresFlagAndDoesNotGrantOtherWebRoles()
    {
        await using var db = CreateDb();
        var session = Guid.NewGuid();
        db.Branches.Add(new Branch { Id = 7, Name = "Centro", Address = "Sucursal" });
        db.Users.Add(new User
        {
            Id = 42, BranchId = 7, Role = UserRole.Cashier, Active = true,
            DeliveryAppEnabled = true, ActiveSessionId = session,
            Email = "cashier@example.com", Name = "Cashier", Phone = "3000000000"
        });
        await db.SaveChangesAsync();
        var repo = new AuthRepository(db, Mock.Of<IPasswordService>());

        Assert.True(await repo.IsSessionCurrentAsync(42, session, "Deliveryman"));
        Assert.True(await repo.IsSessionCurrentAsync(42, session, "Cashier"));
        Assert.False(await repo.IsSessionCurrentAsync(42, session, "Admin"));
        Assert.False(await repo.IsSessionCurrentAsync(42, Guid.NewGuid(), "Deliveryman"));

        (await db.Users.SingleAsync()).DeliveryAppEnabled = false;
        await db.SaveChangesAsync();

        Assert.False(await repo.IsSessionCurrentAsync(42, session, "Deliveryman"));
        Assert.True(await repo.IsSessionCurrentAsync(42, session, "Cashier"));
    }

    private static ApplicationDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options, currentTenant: TestTenantContext.Default, tenantExecutionContext: TestTenantContext.Default);
    }

    private static User AttachTenant(User user)
    {
        var tenant = new Tenant
        {
            Id = 1,
            PublicId = Guid.Parse("86ae3576-33db-483a-9a83-d9087a660651"),
            Name = "Señor Arroz",
            Slug = "senor-arroz",
            IsActive = true,
            Status = TenantStatus.Active,
            AccessVersion = 1,
        };
        var branch = user.Branch ?? new Branch
        {
            Id = user.BranchId > 0 ? user.BranchId : 1,
            Name = "Centro",
            Address = "Sucursal",
        };
        branch.TenantId = tenant.Id;
        branch.Tenant = tenant;
        user.TenantId = tenant.Id;
        user.Tenant = tenant;
        user.BranchId = branch.Id;
        user.Branch = branch;
        return user;
    }
}
