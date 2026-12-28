using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Moq;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Customers.Commands;
using SenorArroz.Application.Features.Customers.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Infrastructure.Repositories;

namespace SenorArroz.Tests;

public sealed class CustomerTenantIsolationTests
{
    [Theory]
    [InlineData("6041234567", null, null)]
    [InlineData("6041234567", "3001111111", "3001111111")]
    [InlineData("3001111111", "6041234567", "3001111111")]
    public async Task CreateCustomer_KeepsFixedLinesOnlyAsContacts(string first, string? second, string? mobile)
    {
        await using var db = CreateDb();
        db.Branches.Add(new Branch { Id = 1, TenantId = 1, Name = "A", Address = "A", Phone1 = "1" });
        await db.SaveChangesAsync();
        var mapper = new Mock<IMapper>();
        mapper.Setup(value => value.Map<CustomerDto>(It.IsAny<object>())).Returns(new CustomerDto());
        var handler = new CreateCustomerHandler(
            new CustomerRepository(db, new FixedTenant(1)),
            new AddressRepository(db, new FixedTenant(1)),
            new NeighborhoodRepository(db),
            mapper.Object,
            Mock.Of<ILoyaltyCycleService>(),
            new FixedTenant(1));

        await handler.Handle(new CreateCustomerCommand
        {
            Name = "Customer", Phone1 = first, Phone2 = second, BranchId = 1
        }, CancellationToken.None);

        var customer = await db.Customers.SingleAsync();
        Assert.Equal(first, customer.Phone1);
        Assert.Equal(second, customer.Phone2);
        if (mobile is null)
            Assert.Empty(db.CustomerPhones);
        else
        {
            var identity = await db.CustomerPhones.SingleAsync();
            Assert.Equal(mobile, identity.PhoneNormalized);
            Assert.True(identity.IsPrimary);
        }
    }

    [Fact]
    public async Task PhoneIdentity_IsGlobalAcrossBranches_ButSeparatedBetweenTenants()
    {
        await using var db = CreateDb();
        var tenantOneBranchA = new Branch { Id = 1, TenantId = 1, Name = "A", Address = "A", Phone1 = "1" };
        var tenantOneBranchB = new Branch { Id = 2, TenantId = 1, Name = "B", Address = "B", Phone1 = "2" };
        var tenantTwoBranch = new Branch { Id = 3, TenantId = 2, Name = "C", Address = "C", Phone1 = "3" };
        db.Branches.AddRange(tenantOneBranchA, tenantOneBranchB, tenantTwoBranch);
        db.Customers.AddRange(
            Customer(10, 1, tenantOneBranchA, "Tenant one", "3001234567"),
            Customer(20, 2, tenantTwoBranch, "Tenant two", "3001234567"));
        using (TestTenantContext.Default.BeginSystemScope())
            await db.SaveChangesAsync();

        var tenantOne = new CustomerRepository(db, new FixedTenant(1));
        var tenantTwo = new CustomerRepository(db, new FixedTenant(2));

        Assert.Equal(10, (await tenantOne.GetByPhoneAsync("+57 300 123 4567", tenantOneBranchB.TenantId))!.Id);
        using (TestTenantContext.Default.BeginTenantScope(2))
            Assert.Equal(20, (await tenantTwo.GetByPhoneAsync("3001234567", tenantTwoBranch.TenantId))!.Id);
        Assert.Null(await tenantOne.GetByIdAsync(20));
    }

    [Fact]
    public async Task ExactMobileSearch_IsGlobalWithinTenant_RegardlessOfOriginBranch()
    {
        await using var db = CreateDb();
        var originBranch = new Branch { Id = 1, TenantId = 1, Name = "Origin", Address = "A", Phone1 = "1" };
        var operatingBranch = new Branch { Id = 2, TenantId = 1, Name = "Operating", Address = "B", Phone1 = "2" };
        db.Branches.AddRange(originBranch, operatingBranch);
        db.Customers.Add(Customer(10, 1, originBranch, "Global mobile", "3022074761"));
        await db.SaveChangesAsync();

        var repository = new CustomerRepository(db, new FixedTenant(1));

        var result = await repository.GetPagedAsync(
            branchId: operatingBranch.Id,
            search: "3022074761",
            active: true,
            page: 1,
            pageSize: 10);

        Assert.Single(result.Items);
        Assert.Equal(10, result.Items.Single().Id);
    }

    [Fact]
    public async Task AddressRepository_DoesNotExposeAnotherTenant()
    {
        await using var db = CreateDb();
        var branchOne = new Branch { Id = 1, TenantId = 1, Name = "A", Address = "A", Phone1 = "1" };
        var branchTwo = new Branch { Id = 2, TenantId = 2, Name = "B", Address = "B", Phone1 = "2" };
        var customerOne = Customer(10, 1, branchOne, "One", "3001111111");
        var customerTwo = Customer(20, 2, branchTwo, "Two", "3002222222");
        db.AddRange(branchOne, branchTwo, customerOne, customerTwo,
            new Address { Id = 100, TenantId = 1, CustomerId = 10, AddressText = "Calle 1", DeliveryFee = 1000 },
            new Address { Id = 200, TenantId = 2, CustomerId = 20, AddressText = "Calle 2", DeliveryFee = 2000 });
        using (TestTenantContext.Default.BeginSystemScope())
            await db.SaveChangesAsync();

        var repository = new AddressRepository(db, new FixedTenant(1));

        Assert.NotNull(await repository.GetByIdAsync(100));
        Assert.Null(await repository.GetByIdAsync(200));
        Assert.False(await repository.DeleteAsync(200));
    }

    [Fact]
    public async Task AddressRepository_CreatesServiceForNeighborhoodBranchWithoutChangingCustomerOrigin()
    {
        await using var db = CreateDb();
        var originBranch = new Branch { Id = 1, TenantId = 1, Name = "Origin", Address = "A", Phone1 = "1" };
        var serviceBranch = new Branch { Id = 2, TenantId = 1, Name = "Service", Address = "B", Phone1 = "2" };
        var customer = Customer(10, 1, originBranch, "Customer", "3001111111");
        var neighborhood = new Neighborhood
        {
            Id = 20,
            TenantId = 1,
            BranchId = serviceBranch.Id,
            Branch = serviceBranch,
            Name = "Target",
            DeliveryFee = 6500,
            Active = true
        };
        db.AddRange(originBranch, serviceBranch, customer, neighborhood);
        await db.SaveChangesAsync();
        var repository = new AddressRepository(db, new FixedTenant(1));

        var address = await repository.CreateAsync(new Address
        {
            TenantId = 1,
            CustomerId = customer.Id,
            NeighborhoodId = neighborhood.Id,
            AddressText = "Calle 10 # 20-30",
            DeliveryFee = neighborhood.DeliveryFee
        });

        Assert.Equal(originBranch.Id, (await db.Customers.FindAsync(customer.Id))!.BranchId);
        var service = Assert.Single(address.BranchServices);
        Assert.Equal(serviceBranch.Id, service.BranchId);
        Assert.Equal(neighborhood.Id, service.NeighborhoodId);
        Assert.Equal(neighborhood.DeliveryFee, service.DeliveryFee);
    }

    [Fact]
    public async Task Reusing_customer_by_phone_adds_submitted_cross_branch_address()
    {
        await using var db = CreateDb();
        var originBranch = new Branch { Id = 1, TenantId = 1, Name = "Origin", Address = "A", Phone1 = "1" };
        var serviceBranch = new Branch { Id = 2, TenantId = 1, Name = "Service", Address = "B", Phone1 = "2" };
        var customer = Customer(10, 1, originBranch, "Customer", "3001111111");
        var neighborhood = new Neighborhood
        {
            Id = 20,
            TenantId = 1,
            BranchId = serviceBranch.Id,
            Branch = serviceBranch,
            Name = "Target",
            DeliveryFee = 6500,
            Active = true
        };
        db.AddRange(originBranch, serviceBranch, customer, neighborhood);
        await db.SaveChangesAsync();

        var mapper = new Mock<IMapper>();
        mapper.Setup(value => value.Map<CustomerDto>(It.IsAny<object>())).Returns(new CustomerDto());
        var handler = new CreateCustomerHandler(
            new CustomerRepository(db, new FixedTenant(1)),
            new AddressRepository(db, new FixedTenant(1)),
            new NeighborhoodRepository(db),
            mapper.Object,
            Mock.Of<ILoyaltyCycleService>(),
            new FixedTenant(1));

        var result = await handler.Handle(new CreateCustomerCommand
        {
            Name = "Customer",
            Phone1 = "3001111111",
            BranchId = originBranch.Id,
            InitialAddress = new CreateCustomerAddressDto
            {
                NeighborhoodId = neighborhood.Id,
                Address = "Calle 10 # 20-30",
                DeliveryFee = 6500,
                IsPrimary = true
            }
        }, CancellationToken.None);

        Assert.False(result.WasCreated);
        var address = Assert.Single(await db.Addresses.Include(value => value.BranchServices).ToListAsync());
        Assert.True(address.IsPrimary);
        Assert.Equal(serviceBranch.Id, Assert.Single(address.BranchServices).BranchId);
        Assert.Equal(originBranch.Id, (await db.Customers.FindAsync(customer.Id))!.BranchId);
    }

    [Fact]
    public async Task New_customer_keeps_origin_branch_and_creates_address_for_another_service_branch()
    {
        await using var db = CreateDb();
        var originBranch = new Branch { Id = 1, TenantId = 1, Name = "Origin", Address = "A", Phone1 = "1" };
        var serviceBranch = new Branch { Id = 2, TenantId = 1, Name = "Service", Address = "B", Phone1 = "2" };
        var neighborhood = new Neighborhood
        {
            Id = 20,
            TenantId = 1,
            BranchId = serviceBranch.Id,
            Branch = serviceBranch,
            Name = "Target",
            DeliveryFee = 6500,
            Active = true
        };
        db.AddRange(originBranch, serviceBranch, neighborhood);
        await db.SaveChangesAsync();

        var mapper = new Mock<IMapper>();
        mapper.Setup(value => value.Map<CustomerDto>(It.IsAny<object>())).Returns(new CustomerDto());
        var loyalty = new Mock<ILoyaltyCycleService>();
        loyalty.Setup(value => value.ApplyLoyaltyPreviewToCustomerDtoAsync(It.IsAny<CustomerDto>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var handler = new CreateCustomerHandler(
            new CustomerRepository(db, new FixedTenant(1)),
            new AddressRepository(db, new FixedTenant(1)),
            new NeighborhoodRepository(db),
            mapper.Object,
            loyalty.Object,
            new FixedTenant(1));

        await handler.Handle(new CreateCustomerCommand
        {
            Name = "New customer",
            Phone1 = "3002222222",
            BranchId = originBranch.Id,
            InitialAddress = new CreateCustomerAddressDto
            {
                NeighborhoodId = neighborhood.Id,
                Address = "Carrera 30 # 40-50",
                DeliveryFee = 6500,
                IsPrimary = true
            }
        }, CancellationToken.None);

        var createdCustomer = Assert.Single(await db.Customers.Include(value => value.Addresses).ToListAsync());
        Assert.Equal(originBranch.Id, createdCustomer.BranchId);
        var address = Assert.Single(await db.Addresses.Include(value => value.BranchServices).ToListAsync());
        Assert.Equal(createdCustomer.Id, address.CustomerId);
        Assert.Equal(serviceBranch.Id, Assert.Single(address.BranchServices).BranchId);
    }

    [Fact]
    public async Task Aggregated_statistics_are_tenant_scoped_and_page_sort_is_stable()
    {
        await using var db = CreateDb();
        var branchOne = new Branch { Id = 1, TenantId = 1, Name = "A", Address = "A", Phone1 = "1" };
        var branchTwo = new Branch { Id = 2, TenantId = 2, Name = "B", Address = "B", Phone1 = "2" };
        var customerOne = Customer(10, 1, branchOne, "Same", "3001111111");
        var customerTwo = Customer(11, 1, branchOne, "Same", "3002222222");
        var foreignCustomer = Customer(20, 2, branchTwo, "Other tenant", "3003333333");
        db.AddRange(branchOne, branchTwo, customerOne, customerTwo, foreignCustomer,
            new Order { TenantId = 1, BranchId = 1, TakenById = 1, CustomerId = 10, Type = OrderType.Onsite, Status = OrderStatus.Delivered, Total = 12000, CreatedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) },
            new Order { TenantId = 1, BranchId = 1, TakenById = 1, CustomerId = 10, Type = OrderType.Onsite, Status = OrderStatus.AwaitingPayment, Total = 99000 },
            new Order { TenantId = 2, BranchId = 2, TakenById = 2, CustomerId = 20, Type = OrderType.Onsite, Status = OrderStatus.Delivered, Total = 50000 });
        using (TestTenantContext.Default.BeginSystemScope())
            await db.SaveChangesAsync();

        var repository = new CustomerRepository(db, new FixedTenant(1));
        var stats = await repository.GetOrderStatisticsForCustomersAsync(new[] { 10, 11, 20 });

        Assert.Single(stats);
        Assert.Equal(1, stats[10].TotalOrders);
        Assert.Equal(1, stats[10].DeliveredOrders);
        Assert.Equal(12000, stats[10].TotalAccumulated);
        Assert.False(stats.ContainsKey(20));
        Assert.False(stats.ContainsKey(11));

        var first = await repository.GetPagedAsync(1, page: 1, pageSize: 1, sortBy: "name");
        var second = await repository.GetPagedAsync(1, page: 2, pageSize: 1, sortBy: "name");
        Assert.Equal(10, Assert.Single(first.Items).Id);
        Assert.Equal(11, Assert.Single(second.Items).Id);
    }

    [Fact]
    public async Task Active_loyalty_steps_respect_tenant_and_branch()
    {
        await using var db = CreateDb();
        db.AddRange(
            new Branch { Id = 1, TenantId = 1, Name = "A", Address = "A", Phone1 = "1" },
            new Branch { Id = 2, TenantId = 2, Name = "B", Address = "B", Phone1 = "2" },
            new LoyaltyCycleStep { TenantId = 1, BranchId = 1, StepIndex = 1, RewardLabel = "Active", IsActive = true },
            new LoyaltyCycleStep { TenantId = 1, BranchId = 1, StepIndex = 2, RewardLabel = "Inactive", IsActive = false },
            new LoyaltyCycleStep { TenantId = 2, BranchId = 2, StepIndex = 1, RewardLabel = "Foreign", IsActive = true });
        using (TestTenantContext.Default.BeginSystemScope())
            await db.SaveChangesAsync();

        var steps = await new LoyaltyCycleStepRepository(db)
            .GetActiveStepsForBranchesAsync(new[] { 1, 2 });

        Assert.Equal("Active", Assert.Single(steps).RewardLabel);
    }

    private static Customer Customer(int id, int tenantId, Branch branch, string name, string phone)
    {
        var customer = new Customer
        {
            Id = id,
            TenantId = tenantId,
            BranchId = branch.Id,
            Branch = branch,
            Name = name,
            Phone1 = phone,
            Active = true
        };
        customer.Phones.Add(new CustomerPhone
        {
            TenantId = tenantId,
            PhoneNormalized = phone,
            IsPrimary = true,
            Active = true
        });
        return customer;
    }

    private static ApplicationDbContext CreateDb() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        currentTenant: TestTenantContext.Default,
        tenantExecutionContext: TestTenantContext.Default);

    private sealed record FixedTenant(int TenantId) : ICurrentTenant
    {
        public Guid? TenantPublicId => null;
        public long? AccessVersion => null;
        public bool HasTenant => true;
    }
}
