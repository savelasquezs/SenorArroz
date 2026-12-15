using AutoMapper;
using MediatR;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Features.Branches.DTOs;
using SenorArroz.Domain.Entities;
using SenorArroz.Domain.Exceptions;
using SenorArroz.Domain.Interfaces.Repositories;
using SenorArroz.Domain.Services;

namespace SenorArroz.Application.Features.Branches.Commands;

public class CreateNeighborhoodHandler : IRequestHandler<CreateNeighborhoodCommand, BranchNeighborhoodDto>
{
    private readonly INeighborhoodRepository _neighborhoodRepository;
    private readonly IBranchRepository _branchRepository;
    private readonly ICurrentUser _currentUser;
    private const int AdvisoryLockNamespace = 146100231;
    private readonly IMapper _mapper;
    private readonly IApplicationDbContext _db;
    private readonly ICurrentTenant _currentTenant;
    private readonly IBranchContext _branchContext;

    public CreateNeighborhoodHandler(
        INeighborhoodRepository neighborhoodRepository,
        IBranchRepository branchRepository,
        ICurrentUser currentUser,
        IMapper mapper,
        IApplicationDbContext db,
        ICurrentTenant currentTenant,
        IBranchContext branchContext)
    {
        _neighborhoodRepository = neighborhoodRepository;
        _branchRepository = branchRepository;
        _currentUser = currentUser;
        _mapper = mapper;
        _db = db;
        _currentTenant = currentTenant;
        _branchContext = branchContext;
    }

    public async Task<BranchNeighborhoodDto> Handle(CreateNeighborhoodCommand request, CancellationToken cancellationToken)
    {
        if (!Roles.IsSuperadminOrAdminOrCashier(_currentUser.Role))
            throw new BusinessException("No tienes permisos para crear barrios");

        await using var transaction = _db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL"
            ? await _db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (request.AssistanceConversationId is int conversationId)
        {
            await WhatsAppAssistance.LockAsync(_db, _currentTenant.TenantId, cancellationToken);
            await WhatsAppCommercialDraft.LockAsync(_db, _currentTenant.TenantId, conversationId, cancellationToken);
            var conversation = await _db.WhatsAppConversations.AsNoTracking().SingleOrDefaultAsync(
                c => c.TenantId == _currentTenant.TenantId && c.Id == conversationId, cancellationToken);
            if (conversation is null || !WhatsAppAttentionService.CanWrite(conversation, _currentUser.Id))
                throw new BranchAccessDeniedException();

            var workBranchId = _branchContext.RequireBranch();
            int? markedSource = conversation.BranchId == workBranchId ? request.BranchId : null;
            var route = await WhatsAppAssistance.ResolveAsync(_db, conversation, workBranchId, markedSource, cancellationToken);
            if (route?.SourceBranchId != request.BranchId)
                throw new BranchAccessDeniedException();
        }
        else if (!Roles.IsSuperadmin(_currentUser.Role) && _currentUser.BranchId != request.BranchId)
            throw new UnauthorizedAccessException("No puedes crear barrios en otra sucursal");

        var branch = await _branchRepository.GetByIdAsync(request.BranchId, cancellationToken);
        if (branch is null || branch.TenantId != _currentTenant.TenantId)
            throw new NotFoundException($"Sucursal con ID {request.BranchId} no encontrada");
        if (request.AssistanceConversationId.HasValue && !branch.IsActive)
            throw new BusinessException("La sucursal seleccionada no está disponible");

        if (transaction is not null)
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({AdvisoryLockNamespace}, {branch.Id})", cancellationToken);

        var name = request.Name.Trim();
        if (await _neighborhoodRepository.NameExistsAsync(name, branch.Id, cancellationToken: cancellationToken))
            throw new BusinessException($"Ya existe un barrio con el nombre '{name}' en esta sucursal");

        var neighborhood = new Neighborhood
        {
            TenantId = branch.TenantId,
            BranchId = branch.Id,
            Name = name,
            DeliveryFee = request.DeliveryFee
        };

        neighborhood = await _neighborhoodRepository.CreateAsync(neighborhood, cancellationToken);

        var neighborhoodDto = _mapper.Map<BranchNeighborhoodDto>(neighborhood);

        // Initialize stats for new neighborhood
        neighborhoodDto.TotalCustomers = 0;
        neighborhoodDto.TotalAddresses = 0;

        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return neighborhoodDto;
    }
}
