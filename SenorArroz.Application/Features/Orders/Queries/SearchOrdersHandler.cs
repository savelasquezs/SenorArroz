using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Features.ReservationDeposits.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Shared.Models;

namespace SenorArroz.Application.Features.Orders.Queries;

public class SearchOrdersHandler : IRequestHandler<SearchOrdersQuery, PagedResult<OrderDto>>
{
    private readonly IOrderRepository _orderRepository;
    private readonly IMapper _mapper;
    private readonly ICurrentUser _currentUser;
    private readonly IApplicationDbContext _context;
    private readonly IBranchContext? _branchContext;

    public SearchOrdersHandler(
        IOrderRepository orderRepository,
        IMapper mapper,
        ICurrentUser currentUser,
        IApplicationDbContext context, IBranchContext? branchContext = null)
    {
        _orderRepository = orderRepository;
        _mapper = mapper;
        _currentUser = currentUser;
        _context = context;
        _branchContext = branchContext;
    }

    public async Task<PagedResult<OrderDto>> Handle(SearchOrdersQuery request, CancellationToken cancellationToken)
    {
        // Filtro de sucursal según rol
        int? branchFilter;
        var isOwnDeliveryHistory =
            Roles.IsDeliveryman(_currentUser.Role)
            && request.DeliveryManId == _currentUser.Id;

        int? originFilter = null;
        if (request.RemoteOnly)
        {
            originFilter = _branchContext?.RequireBranch() ?? _currentUser.BranchId;
            if (!OrderAccessRules.IsManagementRole(_currentUser.Role) || _currentUser.TenantId <= 0
                || originFilter <= 0 || request.BranchId is not > 0 || request.BranchId == originFilter)
                throw new SenorArroz.Domain.Exceptions.BranchAccessDeniedException();
            if (!await _context.Branches.AsNoTracking().AnyAsync(b => b.Id == request.BranchId
                    && b.TenantId == _currentUser.TenantId, cancellationToken))
                throw new SenorArroz.Domain.Exceptions.BranchAccessDeniedException();
            branchFilter = request.BranchId;
        }
        else if (Roles.IsSuperadmin(_currentUser.Role))
        {
            branchFilter = request.BranchId is > 0 ? request.BranchId : null;
        }
        else if (isOwnDeliveryHistory)
        {
            // Domiciliario viendo su historial: todas las sucursales salvo que elija una pestaña (BranchId explícito)
            branchFilter = request.BranchId is > 0 ? request.BranchId : null;
        }
        else
        {
            branchFilter = _currentUser.BranchId;
        }

        // Filtro por día operativo: días calendario en Colombia → rango UTC; incluye pedidos creados en el rango o con ReservedFor en el mismo rango
        DateTime? fromDateUtc = null;
        DateTime? toDateUtc = null;
        if (request.FromDate.HasValue || request.ToDate.HasValue)
        {
            var fromCal = (request.FromDate ?? request.ToDate)!.Value.Date;
            var toCal = (request.ToDate ?? request.FromDate)!.Value.Date;
            (fromDateUtc, toDateUtc) = ColombiaTimeHelper.GetColombiaCalendarDateRangeUtc(fromCal, toCal);
        }

        var transferMatchAmount = !request.RemoteOnly && request.TransferVerificationMode && request.TransferMatchAmount is > 0
            ? request.TransferMatchAmount : null;
        if (transferMatchAmount.HasValue)
            branchFilter = _branchContext?.RequireBranch() ?? _currentUser.BranchId;

        IQueryable<int>? assistedOrderIds = null;
        if (request.IncludeAssistedOrders && request.CustomerId is int customerId && customerId > 0 && !request.RemoteOnly
            && !request.TransferVerificationMode && OrderAccessRules.IsManagementRole(_currentUser.Role)
            && _currentUser.TenantId > 0 && _branchContext?.EffectiveBranchId is int workspace
            && workspace == branchFilter)
        {
            assistedOrderIds = WhatsAppAssistance.AccessibleOrders(_context, _currentUser.TenantId, workspace)
                .Where(order => order.CustomerId == customerId)
                .Select(order => order.Id)
                .Union(await WhatsAppAssistance.CustomerHistoryOrderIdsAsync(_context, _currentUser.TenantId,
                    workspace, _currentUser.Id, customerId, cancellationToken));
        }

        var result = await _orderRepository.SearchOrdersAsync(
            request.SearchTerm,
            branchFilter,
            request.CustomerId,
            request.DeliveryManId,
            request.Status,
            request.Type,
            fromDateUtc,
            toDateUtc,
            request.MinAmount,
            request.MaxAmount,
            request.Page,
            request.PageSize,
            request.SortBy,
            request.SortOrder,
            request.ReservedFromDate,
            request.ReservedToDate,
            request.ExcludeFutureReservations,
            request.BankId,
            request.NeighborhoodId,
            request.IncludeOnsiteActiveInAssignedHistory,
            request.TotalDigitsPrefix,
            request.AppId,
            request.AppPaymentsUnsettledOnly,
            request.TransferVerificationMode, cancellationToken, originBranchId: originFilter,
            activeReservationsOnly: request.ActiveReservationsOnly,
            pendingReservationVerification: request.PendingReservationVerification,
            transferPaymentIds: request.RemoteOnly ? null : request.TransferPaymentIds,
            transferMatchAmount: transferMatchAmount,
            additionalOrderIds: assistedOrderIds);

        var dtos = _mapper.Map<List<OrderDto>>(result.Items);

        // Conservar anticipos incluso después de convertir la reserva a domicilio/recogida.
        var reservationIds = dtos
            .Select(d => d.Id)
            .ToList();

        if (reservationIds.Count > 0)
        {
            var depositRows = await _context.ReservationDeposits
                .AsNoTracking()
                .Include(rd => rd.Bank)
                .Include(rd => rd.App)
                .Include(rd => rd.ReceivedBy)
                .Where(rd => reservationIds.Contains(rd.OrderId))
                .OrderByDescending(rd => rd.ReceivedAt)
                .ToListAsync(cancellationToken);

            var byOrder = depositRows
                .GroupBy(d => d.OrderId)
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var dto in dtos)
            {
                if (!byOrder.TryGetValue(dto.Id, out var list))
                {
                    dto.TotalDeposited = 0;
                    dto.ReservationDeposits = new List<ReservationDepositDto>();
                    continue;
                }

                dto.TotalDeposited = list.Sum(x => x.Amount);
                dto.ReservationDeposits = list.Select(MapReservationDeposit).ToList();
            }
        }

        return new PagedResult<OrderDto>
        {
            Items = dtos,
            TotalCount = result.TotalCount,
            Page = result.Page,
            PageSize = result.PageSize,
            TotalPages = result.TotalPages
        };
    }

    private static ReservationDepositDto MapReservationDeposit(ReservationDeposit d) => new()
    {
        Id = d.Id,
        OrderId = d.OrderId,
        BranchId = d.BranchId,
        Amount = d.Amount,
        IsEffective = d.IsEffective,
        CashAppliedToOrder = d.CashAppliedToOrder,
        BankId = d.BankId,
        BankName = d.Bank?.Name,
        AppId = d.AppId,
        AppName = d.App?.Name,
        ReceivedAt = d.ReceivedAt,
        ReceivedById = d.ReceivedById,
        ReceivedByName = d.ReceivedBy?.Name ?? string.Empty,
        Notes = d.Notes,
        CreatedAt = d.CreatedAt
    };
}
