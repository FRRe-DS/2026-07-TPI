using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Eventos.Dtos;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;
using M8.Notificaciones.Api.Infrastructure.Tiempo;

namespace M8.Notificaciones.Api.Features.Documentos.Services;

/// <summary>
/// Lógica pura (sin I/O) para construir un <see cref="Comprobante"/> en estado PENDIENTE
/// a partir de un evento de negocio (RF-8.4, RF-8.8, RNF-05).
/// </summary>
public static class FabricaComprobantes
{
    public static Comprobante? DesdeEvento(
        EventoEntrada evento,
        DateTimeOffset ahora,
        bool existeComprobanteParaViaje = false)
    {
        if (evento.EventoId is not { } eventoId || eventoId == Guid.Empty)
            return null;

        if (evento.ViajeId is not { } viajeId || viajeId == Guid.Empty)
            return null;

        var motivo = evento.Tipo switch
        {
            TipoEvento.PAGO_CAPTURADO => MotivoComprobante.PAGO,
            TipoEvento.REINTEGRO_REGISTRADO => MotivoComprobante.REINTEGRO,
            TipoEvento.VIAJE_FINALIZADO when !existeComprobanteParaViaje => MotivoComprobante.FINALIZACION_VIAJE,
            _ => (MotivoComprobante?)null
        };

        if (motivo is null)
            return null;

        var cliente = evento.Destinatarios?
            .FirstOrDefault(d => d.Rol == RolDestinatario.CLIENTE && d.UsuarioId is { } id && id != Guid.Empty);

        if (cliente?.UsuarioId is not { } clienteId)
            return null;

        var importe = evento.Detalle?.Importe;
        var moneda = string.IsNullOrWhiteSpace(importe?.Moneda)
            ? null
            : importe.Moneda.Trim().ToUpperInvariant();

        return new Comprobante
        {
            Id = Guid.NewGuid(),
            EventoId = eventoId,
            ViajeId = viajeId,
            PagoId = evento.PagoId,
            ClienteId = clienteId,
            Motivo = motivo.Value,
            Estado = EstadoComprobante.PENDIENTE,
            MontoTotal = importe?.Monto,
            Moneda = moneda,
            CreadoEn = Utc.Normalizar(ahora),
            EmitidoEn = null,
            UrlPdf = null,
            Version = 0
        };
    }
}
