using SenorArroz.Application.Common.Helpers;
using AutoMapper;
using MediatR;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Orders.DTOs;
using SenorArroz.Domain.Interfaces.Repositories;

namespace SenorArroz.Application.Features.Orders.Queries;

public class GetOrderWithDetailsHandler : IRequestHandler<GetOrderWithDetailsQuery, OrderWithDetailsDto?>
{
    private readonly IOrderRepository _orderRepository;
    private readonly IMapper _mapper;
    private readonly ICurrentUser _currentUser;
    private readonly IBranchContext _branch;
    private readonly IApplicationDbContext _db;

    public GetOrderWithDetailsHandler(IOrderRepository orderRepository, IMapper mapper, ICurrentUser currentUser,
        IBranchContext branch, IApplicationDbContext db)
    {
        _orderRepository = orderRepository;
        _mapper = mapper;
        _currentUser = currentUser;
        _branch = branch;
        _db = db;
    }

    public async Task<OrderWithDetailsDto?> Handle(GetOrderWithDetailsQuery request, CancellationToken cancellationToken)
    {
        var order = await _orderRepository.GetByIdWithFullDetailsAsync(request.Id, cancellationToken);
        if (order == null)
            return null;

        await OrderAccessRules.EnsureReadAccessAsync(order, _currentUser, _branch, _db, cancellationToken, allowCustomerHistory: true);

        return _mapper.Map<OrderWithDetailsDto>(order);
    }
}
