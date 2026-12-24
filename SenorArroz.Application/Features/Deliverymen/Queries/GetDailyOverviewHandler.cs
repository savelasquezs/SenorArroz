using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.DeliverymanAdvances.DTOs;
using SenorArroz.Application.Features.Deliverymen.DTOs;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Shared.Models;

namespace SenorArroz.Application.Features.Deliverymen.Queries;

public class GetDailyOverviewHandler : IRequestHandler<GetDailyOverviewQuery, DailyOverviewDto>
{
    private const decimal DefaultBaseAmount = 55000m;

    private readonly IUserRepository _userRepository;
    private readonly IOrderRepository _orderRepository;
    private readonly IDeliverymanAdvanceRepository _advanceRepository;
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branchContext;
    private readonly IMapper _mapper;

    public GetDailyOverviewHandler(
        IUserRepository userRepository,
        IOrderRepository orderRepository,
        IDeliverymanAdvanceRepository advanceRepository,
        IApplicationDbContext db,
        ICurrentUser currentUser,
        IBranchContext branchContext,
        IMapper mapper)
    {
        _userRepository = userRepository;
        _orderRepository = orderRepository;
        _advanceRepository = advanceRepository;
        _db = db;
        _currentUser = currentUser;
        _branchContext = branchContext;
        _mapper = mapper;
    }

    public async Task<DailyOverviewDto> Handle(GetDailyOverviewQuery request, CancellationToken cancellationToken)
    {
        var (fromDate, toDate) = ResolveDateRange(request);
        var branchId = ResolveBranchId(request);
        var isSingleCalendarDay = !(request.FromDate.HasValue && request.ToDate.HasValue);
        var today = ColombiaTimeHelper.GetNowInColombia().Date;
        var isToday = isSingleCalendarDay && (request.Date?.Date ?? today) == today;

        List<DeliverymanDayState> dayStatesForBranchDate = [];
        if (isSingleCalendarDay && branchId.HasValue)
        {
            var colDate = request.Date?.Date ?? ColombiaTimeHelper.GetNowInColombia().Date;
            var colDateOnly = DateOnly.FromDateTime(colDate);
            dayStatesForBranchDate = await _db.DeliverymanDayStates
                .AsNoTracking()
                .Where(s => s.BranchId == branchId.Value && s.Date == colDateOnly)
                .ToListAsync(cancellationToken);
        }

        var stateByBranchAndDm = dayStatesForBranchDate.ToDictionary(s => (s.BranchId, s.DeliverymanId));

        // 1. Pedidos entregados en el rango por instante real de entrega (status_times.delivered)
        var deliveredInRange = await DeliverymanDeliveredOrdersQuery.LoadAllDeliveredInRangeAsync(
            _orderRepository,
            branchId,
            deliveryManId: null,
            fromDate,
            toDate,
            cancellationToken);

        var ordersByDeliveryman = deliveredInRange
            .Where(o => o.DeliveryManId.HasValue)
            .GroupBy(o => o.DeliveryManId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var onTheWayDelivery = await _orderRepository.SearchOrdersAsync(
            searchTerm: null,
            branchId: branchId,
            customerId: null,
            deliveryManId: null,
            status: OrderStatus.OnTheWay,
            type: OrderType.Delivery,
            fromDate: null,
            toDate: null,
            minAmount: null,
            maxAmount: null,
            page: 1,
            pageSize: 2000,
            sortBy: "CreatedAt",
            sortOrder: "desc");
        var onTheWayOnsite = await _orderRepository.SearchOrdersAsync(
            searchTerm: null,
            branchId: branchId,
            customerId: null,
            deliveryManId: null,
            status: OrderStatus.OnTheWay,
            type: OrderType.Onsite,
            fromDate: null,
            toDate: null,
            minAmount: null,
            maxAmount: null,
            page: 1,
            pageSize: 2000,
            sortBy: "CreatedAt",
            sortOrder: "desc");
        var onTheWayCountByDeliveryman = DeliverymanSettlementCycleHelper.UnionOrdersById(onTheWayDelivery.Items, onTheWayOnsite.Items)
            .Where(o => o.DeliveryManId.HasValue)
            .GroupBy(o => o.DeliveryManId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

        // La lista representa la actividad histórica de la sucursal, no la
        // asignación actual del usuario. Incluye trasladados e inactivos.
        var referencedDeliverymanIds = ordersByDeliveryman.Keys
            .Concat(onTheWayCountByDeliveryman.Keys)
            .ToHashSet();
        var allUsers = await _userRepository.GetAllAsync(null, cancellationToken);
        var deliverymen = allUsers
            .Where(u => referencedDeliverymanIds.Contains(u.Id) || isToday && u.DeliveryLoginBlockedAtUtc.HasValue
                && (!branchId.HasValue || u.BranchId == branchId))
            .OrderBy(u => u.Name)
            .ToList();

        // 3. Obtener abonos del período
        var advancesResult = await _advanceRepository.GetPagedAsync(
            deliverymanId: null,
            branchId: branchId,
            fromDate: fromDate,
            toDate: toDate,
            page: 1,
            pageSize: 3000,
            sortBy: "createdAt",
            sortOrder: "desc");

        // 4. Mapear advances a DTOs para la tabla
        var advanceDtos = advancesResult.Items
            .Select(a => _mapper.Map<DeliverymanAdvanceDto>(a))
            .ToList();

        // Indexar una sola vez: cada tarjeta recorre únicamente sus propios abonos.
        var advancesByDeliveryman = advancesResult.Items.ToLookup(a => a.DeliverymanId);

        // 5. Construir stats por domiciliario activo; la lista visible filtra por Delivered en período u OnTheWay (ver más abajo).
        var deliverymenStats = new List<DeliverymanDayStatsDto>();
        foreach (var dm in deliverymen)
        {
            DateTime? lastLiq = null;
            if (isSingleCalendarDay
                && branchId.HasValue
                && stateByBranchAndDm.TryGetValue((branchId.Value, dm.Id), out var dmState))
                lastLiq = dmState.LastLiquidationAtUtc;

            var rawOrders = ordersByDeliveryman.GetValueOrDefault(dm.Id, new List<Order>());
            var orders = DeliverymanSettlementCycleHelper.FilterOrdersForCycle(
                rawOrders, fromDate, toDate, lastLiq, isSingleCalendarDay);

            var totalAdvances = advancesByDeliveryman[dm.Id]
                .Where(a => DeliverymanSettlementCycleHelper.IsAdvanceInSettlementCycle(
                    a.CreatedAt, fromDate, toDate, lastLiq, isSingleCalendarDay))
                .Sum(a => a.Amount);

            var baseAmount = DefaultBaseAmount;

            var totalCash = DeliverymanSettlementCycleHelper.SumCashFromOrders(orders);
            var totalDeliveryFee = orders.Sum(o => o.DeliveryFee ?? 0);
            var avgTime = CalculateAverageDeliveryTimeMinutes(orders);
            var cashToDeliver = totalCash + baseAmount - totalAdvances;
            var currentBalance = cashToDeliver;

            deliverymenStats.Add(new DeliverymanDayStatsDto
            {
                DeliverymanId = dm.Id,
                DeliverymanName = dm.Name,
                OrdersCount = orders.Count,
                TotalCollected = totalCash,
                TotalAdvances = totalAdvances,
                TotalDeliveryFee = totalDeliveryFee,
                CashToDeliver = cashToDeliver,
                BaseAmount = baseAmount,
                CurrentBalance = currentBalance,
                AverageDeliveryTimeMinutes = avgTime,
                DayBlocked = false,
                LiquidationMode = DeliverymanDayLiquidationMode.None,
                OrdersOnTheWayCount = onTheWayCountByDeliveryman.GetValueOrDefault(dm.Id, 0)
            });
        }

        if (isSingleCalendarDay)
        {
            var dmById = deliverymen.ToDictionary(d => d.Id);
            foreach (var st in deliverymenStats)
            {
                if (!dmById.TryGetValue(st.DeliverymanId, out var dmUser))
                    continue;
                if (branchId.HasValue
                    && stateByBranchAndDm.TryGetValue((branchId.Value, st.DeliverymanId), out var ds))
                {
                    st.DayBlocked = ds.Blocked;
                    st.LiquidationMode = ds.LiquidationMode;
                }
                if (isToday && dmUser.DeliveryLoginBlockedAtUtc.HasValue)
                    st.DayBlocked = true;
            }
        }

        // Vista gestión: domiciliarios con al menos un pedido Delivered en el período (fecha real de entrega) o al menos un OnTheWay.
        // Las cifras de la tarjeta siguen usando el ciclo de liquidación (OrdersCount, efectivo, etc.).
        var visibleDeliverymanIds = ordersByDeliveryman.Keys
            .Concat(onTheWayCountByDeliveryman.Where(kv => kv.Value > 0).Select(kv => kv.Key))
            .ToHashSet();
        var deliverymenVisible = deliverymenStats
            .Where(s => visibleDeliverymanIds.Contains(s.DeliverymanId) || isToday && s.DayBlocked)
            .ToList();
        var visibleIds = deliverymenVisible.Select(s => s.DeliverymanId).ToHashSet();
        var advancesVisible = advanceDtos.Where(a => visibleIds.Contains(a.DeliverymanId)).ToList();

        return new DailyOverviewDto
        {
            Deliverymen = deliverymenVisible,
            Advances = advancesVisible
        };
    }

    private static (DateTime from, DateTime to) ResolveDateRange(GetDailyOverviewQuery request)
    {
        DateTime fromUtc;
        DateTime toUtc;
        if (request.FromDate.HasValue && request.ToDate.HasValue)
        {
            fromUtc = ColombiaTimeHelper.ConvertColombiaToUtc(request.FromDate.Value);
            var toDate = request.ToDate.Value;
            if (toDate.TimeOfDay == TimeSpan.Zero)
                toDate = toDate.Date.AddDays(1).AddTicks(-1);
            toUtc = ColombiaTimeHelper.ConvertColombiaToUtc(toDate);
        }
        else
        {
            // Fecha del día en Colombia (no UTC): abonos y pedidos del "día" que ve el usuario
            var date = request.Date?.Date ?? ColombiaTimeHelper.GetNowInColombia().Date;
            fromUtc = ColombiaTimeHelper.ConvertColombiaToUtc(date);
            toUtc = ColombiaTimeHelper.ConvertColombiaToUtc(date.AddDays(1).AddTicks(-1));
        }
        return (fromUtc, toUtc);
    }

    private int? ResolveBranchId(GetDailyOverviewQuery request)
    {
        return _branchContext.RequireBranch(request.BranchId);
    }

    private static int CalculateAverageDeliveryTimeMinutes(List<Order> orders)
    {
        if (orders.Count == 0) return 0;
        var totalMs = 0.0;
        var count = 0;
        foreach (var order in orders)
        {
            var statusTimes = order.GetStatusTimes();
            if (statusTimes.TryGetValue("ready", out var readyTime) &&
                statusTimes.TryGetValue("delivered", out var deliveredTime))
            {
                totalMs += (deliveredTime - readyTime).TotalMilliseconds;
                count++;
            }
        }
        if (count == 0) return 0;
        return (int)Math.Round(totalMs / count / 1000 / 60);
    }
}
