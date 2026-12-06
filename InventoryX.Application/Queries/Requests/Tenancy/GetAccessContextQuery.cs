using InventoryX.Application.DTOs.Tenancy;
using MediatR;

namespace InventoryX.Application.Queries.Requests.Tenancy;

public sealed record GetAccessContextQuery : IRequest<AccessContextDto>;
