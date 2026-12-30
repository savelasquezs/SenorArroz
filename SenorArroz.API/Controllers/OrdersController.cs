using SenorArroz.API.Filters;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MediatR;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Common.Services;
using SenorArroz.Application.Features.Orders.Commands;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Application.Features.Orders.Queries;
using SenorArroz.Domain.Enums;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Infrastructure.Data;
using SenorArroz.Shared.Constants;
using SenorArroz.Shared.Models;

namespace SenorArroz.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class OrdersController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly IClock _clock;
    private readonly IUserRepository _userRepository;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branchContext;
    private readonly ICurrentTenant _currentTenant;
    private readonly ApplicationDbContext _db;

    public OrdersController(
        IMediator mediator,
        IClock clock,
        IUserRepository userRepository,
        ICurrentUser currentUser,
        IBranchContext branchContext,
        ICurrentTenant currentTenant,
        ApplicationDbContext db)
    {
        _mediator = mediator;
        _clock = clock;
        _userRepository = userRepository;
        _currentUser = currentUser;
        _branchContext = branchContext;
        _currentTenant = currentTenant;
        _db = db;
    }

    /// <summary>
    /// Obtiene una lista paginada de pedidos.
    /// Por defecto filtra las órdenes del día actual.
    /// </summary>
    /// <param name="page">Número de página (default: 1)</param>
    /// <param name="pageSize">Tamaño de página (default: 10)</param>
    /// <param name="sortBy">Campo por el cual ordenar</param>
    /// <param name="sortOrder">Orden ascendente (asc) o descendente (desc)</param>
    /// <param name="branchId">ID de sucursal para filtrar (solo superadmin)</param>
    /// <param name="fromDate">Fecha inicial del filtro (default: inicio del día actual)</param>
    /// <param name="toDate">Fecha final del filtro (default: fin del día actual)</param>
    /// <param name="forKitchen">Si es true, solo estados de cocina y oculta pedidos programados hasta prepareAt; reservas «del día» usan calendario Colombia</param>
    [HttpGet]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetOrders(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string? sortBy = null,
        [FromQuery] string sortOrder = "asc",
        [FromQuery] int? branchId = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] bool forKitchen = false)
    {
        var query = new GetOrdersQuery
        {
            Page = page,
            PageSize = pageSize,
            SortBy = sortBy,
            SortOrder = sortOrder,
            BranchId = _branchContext.ResolveOptional(branchId),
            FromDate = fromDate,
            ToDate = toDate,
            ForKitchen = forKitchen
        };

        var result = await _mediator.Send(query);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Obtiene un pedido por ID
    /// </summary>
    [HttpGet("{id}")]
    public async Task<ActionResult<OrderDto>> GetOrder(int id)
    {
        var query = new GetOrderByIdQuery { Id = id };
        var result = await _mediator.Send(query);
        
        if (result == null)
            return NotFound();
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Obtiene un pedido con todos los detalles (productos, pagos, etc.)
    /// </summary>
    [HttpGet("{id}/details")]
    public async Task<ActionResult<OrderWithDetailsDto>> GetOrderWithDetails(int id)
    {
        var query = new GetOrderWithDetailsQuery { Id = id };
        var result = await _mediator.Send(query);
        
        if (result == null)
            return NotFound();
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Obtiene pedidos por estado
    /// </summary>
    [HttpGet("by-status/{status}")]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetOrdersByStatus(
        OrderStatus status,
        [FromQuery] int? branchId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string? sortBy = null,
        [FromQuery] string sortOrder = "asc")
    {
        var query = new GetOrdersByStatusQuery
        {
            Status = status,
            BranchId = _branchContext.ResolveOptional(branchId),
            Page = page,
            PageSize = pageSize,
            SortBy = sortBy,
            SortOrder = sortOrder
        };

        var result = await _mediator.Send(query);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Date-scoped kitchen totals with batched product/category lines.
    /// </summary>
    /// <summary>Durable announcements for one kitchen terminal. Null after starts
    /// a fresh terminal from the last two minutes, without replaying a whole shift.</summary>
    [HttpGet("kitchen/voice-events")]
    [Authorize(Roles = "Kitchen,Admin,Superadmin")]
    public async Task<ActionResult> GetKitchenVoiceEvents(
        [FromQuery] int? after = null, [FromQuery] int? branchId = null,
        CancellationToken cancellationToken = default)
    {
        var scopedBranchId = _branchContext.RequireBranch(branchId);
        if (!_currentTenant.HasTenant) return Forbid();
        if (after is < 0) return BadRequest("Invalid cursor.");

        var query = _db.KitchenVoiceEvents.AsNoTracking().Where(e =>
            e.TenantId == _currentTenant.TenantId && e.BranchId == scopedBranchId
            && _db.Orders.Any(o => o.Id == e.OrderId && o.BranchId == scopedBranchId));
        var latest = after is null
            ? await query.MaxAsync(e => (int?)e.Id, cancellationToken) ?? 0
            : 0;
        var page = after is null
            ? query.Where(e => e.Id <= latest && e.CreatedAt >= _clock.UtcNow.AddMinutes(-2))
            : query.Where(e => e.Id > after.Value);

        const int pageSize = 100;
        var events = await page.OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.OrderId, e.Kind, e.BranchId })
            .Take(pageSize + 1).ToListAsync(cancellationToken);
        var hasMore = events.Count > pageSize;
        if (hasMore) events.RemoveAt(pageSize);
        var cursor = events.Count > 0 && (after is not null || hasMore)
            ? events[^1].Id
            : after ?? latest;
        return Ok(new { cursor, hasMore, events });
    }

    [HttpGet("kitchen-summary")]
    [Authorize(Roles = "Admin,Superadmin,Kitchen")]
    public async Task<ActionResult<List<KitchenSummaryOrderDto>>> KitchenSummary(
        [FromQuery] DateTime date, [FromQuery] int? branchId = null,
        CancellationToken cancellationToken = default)
    {
        if (date == default) return BadRequest("Se requiere una fecha.");
        var query = new GetKitchenSummaryQuery
        {
            ColombiaDate = date.Date,
            BranchId = _branchContext.ResolveOptional(branchId)
        };
        return Ok(await _mediator.Send(query, cancellationToken));
    }

    /// <summary>
    /// Busca pedidos con filtros avanzados
    /// </summary>
    [HttpPost("search")]
    [AllowCrossBranchOrderContext]
    [Authorize(Roles = "Admin,Superadmin,Cashier,Kitchen")]
    public async Task<ActionResult<PagedResult<OrderDto>>> SearchOrders([FromBody] OrderSearchDto searchDto, CancellationToken cancellationToken = default)
    {
        var query = new SearchOrdersQuery
        {
            SearchTerm = searchDto.SearchTerm,
            BranchId = searchDto.RemoteOnly ? searchDto.BranchId : _branchContext.ResolveOptional(searchDto.BranchId),
            RemoteOnly = searchDto.RemoteOnly,
            CustomerId = searchDto.CustomerId,
            IncludeAssistedOrders = searchDto.IncludeAssistedOrders,
            DeliveryManId = searchDto.DeliveryManId,
            BankId = searchDto.BankId,
            AppId = searchDto.AppId,
            AppPaymentsUnsettledOnly = searchDto.AppPaymentsUnsettledOnly,
            TransferVerificationMode = searchDto.TransferVerificationMode,
            TransferPaymentIds = searchDto.TransferPaymentIds,
            TransferMatchAmount = searchDto.TransferMatchAmount,
            TotalDigitsPrefix = searchDto.TotalDigitsPrefix,
            Status = searchDto.Status,
            Type = searchDto.Type,
            FromDate = searchDto.FromDate,
            ToDate = searchDto.ToDate,
            ReservedFromDate = searchDto.ReservedFromDate,
            ReservedToDate = searchDto.ReservedToDate,
            MinAmount = searchDto.MinAmount,
            MaxAmount = searchDto.MaxAmount,
            Page = searchDto.Page,
            PageSize = searchDto.PageSize,
            SortBy = searchDto.SortBy,
            SortOrder = searchDto.SortOrder,
            ExcludeFutureReservations = searchDto.ExcludeFutureReservations,
            ActiveReservationsOnly = searchDto.ActiveReservationsOnly,
            PendingReservationVerification = searchDto.PendingReservationVerification,
            NeighborhoodId = searchDto.NeighborhoodId,
            IncludeOnsiteActiveInAssignedHistory = searchDto.IncludeOnsiteActiveInAssignedHistory
        };

        var result = await _mediator.Send(query, cancellationToken);
        return Ok(WithStatusTransitions(result));
    }

    [HttpGet("deliveryman-options")]
    [AllowCrossBranchOrderContext]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<List<OrderDeliverymanOptionDto>>> GetDeliverymanOptions(
        [FromQuery] DateTime? fromDate, [FromQuery] DateTime? toDate,
        [FromQuery] int? branchId, [FromQuery] bool remoteOnly, CancellationToken cancellationToken)
    {
        var query = new GetOrderDeliverymanOptionsQuery(fromDate, toDate,
            remoteOnly ? branchId : _branchContext.ResolveOptional(branchId), remoteOnly);
        return Ok(await _mediator.Send(query, cancellationToken));
    }

    /// <summary>
    /// Crea un nuevo pedido
    /// </summary>
    [HttpPost]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<OrderDto>> CreateOrder([FromBody] CreateOrderDto orderDto)
    {
        var allowAssignedWhatsAppOperationalBranch = orderDto.WhatsAppConversationId.HasValue
            && orderDto.BranchId != _currentUser.BranchId
            && Roles.IsCashier(_currentUser.Role);

        var command = new CreateOrderCommand
        {
            Order = orderDto,
            AllowAssignedWhatsAppOperationalBranch = allowAssignedWhatsAppOperationalBranch
        };
        var result = await _mediator.Send(command);
        
        return CreatedAtAction(nameof(GetOrder), new { id = result.Id }, result);
    }

    /// <summary>
    /// Actualiza un pedido existente
    /// </summary>
    [HttpPut("{id}")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<OrderDto>> UpdateOrder(int id, [FromBody] UpdateOrderDto orderDto)
    {
        var command = new UpdateOrderCommand
        {
            Id = id,
            Order = orderDto
        };
        
        var result = await _mediator.Send(command);
        OrderAccessRules.EnsureReturnedScope(result.BranchId, result.OriginBranchId, _currentUser, _branchContext);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Cambia de sucursal pedidos activos. Superadmin puede reasignar pagos
    /// bancarios ordinarios aún no cerrados, sin mover dinero físicamente.
    /// </summary>
    [HttpPut("{id}/transfer-branch")]
    [Authorize(Roles = "Superadmin,Admin,Cashier")]
    public async Task<ActionResult<OrderDto>> TransferOrderBranch(
        int id, [FromBody] TransferOrderBranchDto transfer)
    {
        var result = await _mediator.Send(new TransferOrderBranchCommand
        {
            Id = id,
            TargetBranchId = transfer.TargetBranchId,
            BankPaymentChanges = transfer.BankPaymentChanges ?? []
        });
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Cambia el estado de un pedido
    /// </summary>
    [HttpPut("{id}/status")]
    [Authorize(Roles = "Admin,Superadmin,Cashier,Kitchen,Deliveryman")]
    public Task<ActionResult<OrderDto>> ChangeOrderStatus(int id, [FromBody] ChangeOrderStatusDto statusDto)
        => ApplyStatusChange(new() { Id = id, StatusChange = statusDto });

    [HttpPut("{id}/kitchen-ready")]
    [Authorize(Roles = "Admin,Superadmin,Kitchen")]
    public Task<ActionResult<OrderDto>> MarkKitchenReady(int id)
        => ApplyStatusChange(new()
        {
            Id = id,
            KitchenReady = true,
            StatusChange = new() { Status = OrderStatus.Ready }
        });

    private async Task<ActionResult<OrderDto>> ApplyStatusChange(ChangeOrderStatusCommand command)
    {
        var result = await _mediator.Send(command);
        OrderAccessRules.EnsureReturnedScope(result.BranchId, result.OriginBranchId, _currentUser, _branchContext);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Asigna un domiciliario a un pedido
    /// </summary>
    [HttpPut("{id}/assign-delivery")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<OrderDto>> AssignDeliveryMan(int id, [FromBody] AssignDeliveryManDto assignmentDto)
    {
        var command = new AssignDeliveryManCommand
        {
            Id = id,
            Assignment = assignmentDto
        };
        
        var result = await _mediator.Send(command);
        OrderAccessRules.EnsureReturnedScope(result.BranchId, result.OriginBranchId, _currentUser, _branchContext);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Desasigna el domiciliario de un pedido
    /// </summary>
    [HttpPut("{id}/unassign-delivery")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<OrderDto>> UnassignDeliveryMan(int id)
    {
        var command = new UnassignDeliveryManCommand { Id = id };
        var result = await _mediator.Send(command);
        OrderAccessRules.EnsureReturnedScope(result.BranchId, result.OriginBranchId, _currentUser, _branchContext);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Marca si el efectivo pendiente ya se cobró en la sucursal (domiciliario no cobra en entrega; cuadre de caja usa el snapshot).
    /// </summary>
    [HttpPut("{id}/paid-in-store-cash")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<OrderDto>> SetPaidInStoreCash(int id, [FromBody] SetOrderPaidInStoreCashDto body)
    {
        var command = new SetOrderPaidInStoreCashCommand
        {
            OrderId = id,
            PaidInStoreCash = body.PaidInStoreCash,
            PaidInStoreCashAmount = body.PaidInStoreCashAmount
        };
        var result = await _mediator.Send(command);
        OrderAccessRules.EnsureReturnedScope(result.BranchId, result.OriginBranchId, _currentUser, _branchContext);
        return Ok(result);
    }

    /// <summary>
    /// Cancela un pedido (Admin/Superadmin/Cashier), requiere razón y elimina pagos asociados vía repositorio.
    /// </summary>
    [HttpPut("{id}/cancel")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<OrderDto>> CancelOrder(int id, [FromBody] CancelOrderDto cancellationDto)
    {
        var command = new CancelOrderCommand
        {
            Id = id,
            Cancellation = cancellationDto
        };
        
        var result = await _mediator.Send(command);
        OrderAccessRules.EnsureReturnedScope(result.BranchId, result.OriginBranchId, _currentUser, _branchContext);
        return Ok(WithStatusTransitions(result));
    }

    /// <summary>
    /// Elimina un pedido
    /// </summary>
    [HttpDelete("{id}")]
    [Authorize(Roles = "Admin,Superadmin")]
    public async Task<ActionResult> DeleteOrder(int id)
    {
        var existing = await _mediator.Send(new GetOrderByIdQuery { Id = id });
        if (existing == null)
            return NotFound();
        OrderAccessRules.EnsureReturnedScope(existing.BranchId, existing.OriginBranchId, _currentUser, _branchContext);
        var command = new DeleteOrderCommand { Id = id };
        await _mediator.Send(command);
        return NoContent();
    }

    // Endpoints específicos para cocina
    /// <summary>
    /// Obtiene pedidos en preparación (para cocina)
    /// </summary>
    [HttpGet("kitchen/preparation")]
    [Authorize(Roles = "Admin,Superadmin,Kitchen")]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetOrdersInPreparation(
        [FromQuery] int? branchId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        var query = new GetOrdersByStatusQuery
        {
            Status = OrderStatus.InPreparation,
            BranchId = _branchContext.ResolveOptional(branchId),
            Page = page,
            PageSize = pageSize
        };

        var result = await _mediator.Send(query);
        return Ok(result);
    }

    // Endpoints específicos para domiciliarios
    /// <summary>
    /// Obtiene pedidos listos para entrega (para domiciliarios)
    /// </summary>
    [HttpGet("delivery/ready")]
    [Authorize(Roles = "Admin,Superadmin,Deliveryman")]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetReadyOrders(
        [FromQuery] int? branchId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        CancellationToken cancellationToken = default)
    {
        var query = new GetOrdersByStatusQuery
        {
            Status = OrderStatus.Ready,
            TypeFilter = OrderType.Delivery, // Solo mostrar pedidos de tipo Delivery
            BranchId = _branchContext.ResolveOptional(branchId),
            Page = page,
            PageSize = pageSize
        };

        var result = await _mediator.Send(query, cancellationToken);
        return Ok(result);
    }

    /// <summary>
    /// Resumen de pedidos asignados al domiciliario agrupados por sucursal (mismo criterio de fechas que el historial).
    /// <paramref name="status"/> opcional (p. ej. Delivered) para contar solo entregas.
    /// </summary>
    [HttpGet("delivery/assigned/{deliveryManId:int}/branch-summary")]
    [Authorize(Roles = "Admin,Superadmin,Deliveryman,Cashier")]
    public async Task<ActionResult<List<DeliverymanAssignedBranchSummaryDto>>> GetAssignedOrdersBranchSummary(
        int deliveryManId,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] OrderStatus? status = null,
        [FromQuery] bool includeOnsiteActiveInHistory = false)
    {
        var role = User.FindFirst(ClaimTypes.Role)?.Value;
        if (string.Equals(role, "Deliveryman", StringComparison.OrdinalIgnoreCase))
        {
            var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!int.TryParse(userIdClaim, out var userId) || userId != deliveryManId)
                return Forbid();
        }
        else
        {
            var gate = await EnsureMayQueryDeliverymanStaffAsync(deliveryManId, branchQueryFilter: null, HttpContext.RequestAborted);
            if (gate != null) return gate;
        }

        var query = new GetDeliverymanAssignedBranchSummaryQuery
        {
            DeliveryManId = deliveryManId,
            FromDate = fromDate,
            ToDate = toDate,
            Status = status,
            IncludeOnsiteActiveInHistory = includeOnsiteActiveInHistory
        };

        var result = await _mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// Barrios distintos donde el domiciliario tuvo pedidos en el mismo criterio de fechas que el historial
    /// (opcionalmente filtrado por sucursal y estado).
    /// </summary>
    [HttpGet("delivery/assigned/{deliveryManId:int}/neighborhoods")]
    [Authorize(Roles = "Admin,Superadmin,Deliveryman,Cashier")]
    public async Task<ActionResult<List<DeliverymanHistoryNeighborhoodDto>>> GetDeliverymanHistoryNeighborhoods(
        int deliveryManId,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int? branchId = null,
        [FromQuery] OrderStatus? status = null)
    {
        var role = User.FindFirst(ClaimTypes.Role)?.Value;
        if (string.Equals(role, "Deliveryman", StringComparison.OrdinalIgnoreCase))
        {
            var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!int.TryParse(userIdClaim, out var userId) || userId != deliveryManId)
                return Forbid();
        }
        else
        {
            var gate = await EnsureMayQueryDeliverymanStaffAsync(deliveryManId, branchId, HttpContext.RequestAborted);
            if (gate != null) return gate;
        }

        var query = new GetDeliverymanHistoryNeighborhoodsQuery
        {
            DeliveryManId = deliveryManId,
            FromDate = fromDate,
            ToDate = toDate,
            BranchId = branchId is > 0 ? branchId : null,
            Status = status
        };

        var result = await _mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// Obtiene pedidos asignados a un domiciliario.
    /// Si se envía <paramref name="fromDate"/> y/o <paramref name="toDate"/>, filtra por <c>CreatedAt</c> en ese rango (inclusive por día calendario, interpretado en UTC).
    /// Si no se envían fechas, no se aplica filtro de fechas (útil para pedidos en ruta).
    /// <paramref name="branchId"/> (opcional): para el domiciliario, acota el historial a una sucursal (pestañas).
    /// <paramref name="status"/> (opcional): filtra por estado del pedido (p. ej. entregados en el historial).
    /// <paramref name="type"/> (opcional): filtra por tipo de pedido (p. ej. solo <c>Delivery</c> para la lista en ruta).
    /// <paramref name="includeOnsiteActiveInHistory"/> (opcional): con <paramref name="status"/> = <c>Delivered</c> y fechas,
    /// incluye también pedidos <c>Onsite</c> en <c>OnTheWay</c> del mismo domiciliario (historial unificado en la app).
    /// <paramref name="neighborhoodId"/> (opcional): filtra por barrio de la dirección del pedido.
    /// </summary>
    [HttpGet("delivery/assigned/{deliveryManId}")]
    [Authorize(Roles = "Admin,Superadmin,Deliveryman,Cashier")]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetAssignedOrders(
        int deliveryManId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int? branchId = null,
        [FromQuery] OrderStatus? status = null,
        [FromQuery] OrderType? type = null,
        [FromQuery] bool includeOnsiteActiveInHistory = false,
        [FromQuery] int? neighborhoodId = null)
    {
        var role = User.FindFirst(ClaimTypes.Role)?.Value;
        if (string.Equals(role, "Deliveryman", StringComparison.OrdinalIgnoreCase))
        {
            var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!int.TryParse(userIdClaim, out var userId) || userId != deliveryManId)
                return Forbid();
        }
        else
        {
            var gate = await EnsureMayQueryDeliverymanStaffAsync(deliveryManId, branchId, HttpContext.RequestAborted);
            if (gate != null) return gate;
        }

        DateTime? fromUtc = null;
        DateTime? toUtc = null;
        if (fromDate.HasValue || toDate.HasValue)
        {
            var from = (fromDate ?? toDate)!.Value.Date;
            var to = (toDate ?? fromDate)!.Value.Date;
            (fromUtc, toUtc) = ColombiaTimeHelper.GetColombiaCalendarDateRangeUtc(from, to);
        }

        var query = new SearchOrdersQuery
        {
            DeliveryManId = deliveryManId,
            BranchId = branchId is > 0 ? branchId : null,
            Status = status,
            Type = type,
            IncludeOnsiteActiveInAssignedHistory = includeOnsiteActiveInHistory,
            NeighborhoodId = neighborhoodId is > 0 ? neighborhoodId : null,
            Page = page,
            PageSize = pageSize,
            FromDate = fromUtc,
            ToDate = toUtc,
            SortBy = "CreatedAt",
            SortOrder = "desc"
        };

        var result = await _mediator.Send(query);
        return Ok(result);
    }

    // Endpoints para reservas
    /// <summary>
    /// Obtiene reservas para una fecha específica
    /// </summary>
    [HttpGet("reservations/date")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetReservationsForDate(
        [FromQuery] DateTime date,
        [FromQuery] int? branchId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        var query = new SearchOrdersQuery
        {
            Type = OrderType.Reservation,
            FromDate = date.Date,
            ToDate = date.Date.AddDays(1).AddTicks(-1),
            BranchId = _branchContext.ResolveOptional(branchId),
            Page = page,
            PageSize = pageSize
        };

        var result = await _mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// Obtiene reservas próximas
    /// </summary>
    [HttpGet("reservations/upcoming")]
    [Authorize(Roles = "Admin,Superadmin,Cashier")]
    public async Task<ActionResult<PagedResult<OrderDto>>> GetUpcomingReservations(
        [FromQuery] int? branchId = null,
        [FromQuery] int hours = 24,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        var query = new SearchOrdersQuery
        {
            Type = OrderType.Reservation,
            FromDate = _clock.UtcNow,
            ToDate = _clock.UtcNow.AddHours(hours),
            BranchId = _branchContext.ResolveOptional(branchId),
            Page = page,
            PageSize = pageSize
        };

        var result = await _mediator.Send(query);
        return Ok(result);
    }

    // Endpoints específicos para domiciliarios - Autoasignación
    /// <summary>
    /// Obtiene pedidos disponibles para autoasignación (solo para domiciliarios)
    /// </summary>
    [HttpGet("delivery/available")]
    [Authorize(Roles = "Deliveryman")]
    public async Task<ActionResult<List<OrderDto>>> GetAvailableOrdersForDelivery(
        [FromQuery] int? branchId = null,
        CancellationToken cancellationToken = default)
    {
        var query = new GetAvailableOrdersForDeliveryQuery
        {
            BranchId = branchId
        };

        var result = await _mediator.Send(query, cancellationToken);
        return Ok(result);
    }

    /// <summary>
    /// Obtiene domicilios tomados o en preparación únicamente cuando el
    /// domiciliario autenticado se encuentra dentro del radio de su sucursal.
    /// </summary>
    [HttpPost("delivery/preparation/near-branch")]
    [Authorize(Roles = "Deliveryman")]
    public async Task<ActionResult<List<OrderDto>>> GetPreparationOrdersNearBranch(
        [FromBody] DeliveryPreparationLocationDto location)
    {
        var result = await _mediator.Send(new GetPreparationOrdersNearBranchQuery
        {
            Latitude = location.Latitude,
            Longitude = location.Longitude,
        });

        return Ok(result);
    }

    /// <summary>
    /// Autoasigna pedidos a sí mismo (solo para domiciliarios)
    /// </summary>
    [HttpPost("delivery/self-assign")]
    [Authorize(Roles = "Deliveryman")]
    public async Task<ActionResult<List<OrderDto>>> SelfAssignOrders([FromBody] SelfAssignOrdersDto request)
    {
        var command = new SelfAssignOrdersCommand
        {
            OrderIds = request.OrderIds,
            ProposalId = request.ProposalId,
            ExpectedPlanVersion = request.ExpectedPlanVersion,
            ModifiedProposal = request.ModifiedProposal,
            SelectionFingerprint = request.SelectionFingerprint
        };

        var result = await _mediator.Send(command);
        return Ok(result);
    }

    /// <summary>
    /// Admin/cajero consultando datos de un domiciliario por id de usuario: debe ser rol domiciliario y de la misma sucursal.
    /// Superadmin sin restricción. No usar cuando el caller es domiciliario (validación propia).
    /// </summary>
    /// <param name="branchQueryFilter">Si viene &gt; 0, debe coincidir con la sucursal del usuario autenticado.</param>
    private async Task<ActionResult?> EnsureMayQueryDeliverymanStaffAsync(
        int deliveryManUserId,
        int? branchQueryFilter,
        CancellationToken cancellationToken)
    {
        var role = User.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty;
        if (Roles.IsSuperadmin(role))
            return null;

        if (Roles.IsDeliveryman(role))
            return null;

        var dm = await _userRepository.GetByIdAsync(deliveryManUserId, cancellationToken);
        if (dm == null)
            return NotFound();
        // El historial sigue disponible si se retira el permiso de entrega.
        if (dm.BranchId != _currentUser.BranchId)
            return Forbid();
        if (branchQueryFilter is > 0 && branchQueryFilter.Value != _currentUser.BranchId)
            return Forbid();

        return null;
    }

    private T WithStatusTransitions<T>(T order) where T : OrderDto
    {
        order.AllowedStatusTransitions = Roles.IsDeliveryman(_currentUser.Role)
            && order.DeliveryManId != _currentUser.Id
            ? []
            : OrderBusinessRulesService.GetAllowedStatusTransitions(order.Status, order.Type,
                order.ExternalFulfillmentProvider, _currentUser.Role);
        return order;
    }

    private PagedResult<OrderDto> WithStatusTransitions(PagedResult<OrderDto> page)
    {
        foreach (var order in page.Items)
            WithStatusTransitions(order);
        return page;
    }
}
