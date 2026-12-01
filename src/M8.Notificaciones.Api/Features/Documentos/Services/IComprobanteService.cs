using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;

namespace M8.Notificaciones.Api.Features.Documentos.Services;

public interface IComprobanteService
{
    Task<Comprobante> GenerarAsync(
        Guid eventoId,
        Guid viajeId,
        Guid clienteId,
        Guid? pagoId,
        MotivoComprobante motivo,
        decimal? montoTotal,
        string? moneda,
        CancellationToken ct = default);
}
