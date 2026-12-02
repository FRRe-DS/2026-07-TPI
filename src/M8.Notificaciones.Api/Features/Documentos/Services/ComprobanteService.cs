using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Api.Infrastructure.Tiempo;

namespace M8.Notificaciones.Api.Features.Documentos.Services;

public class ComprobanteService : IComprobanteService
{
    private readonly M8DbContext _db;
    private readonly IComprobantePdfService _pdfService;
    private readonly ILogger<ComprobanteService> _logger;
    private readonly TimeProvider _reloj;

    public ComprobanteService(
        M8DbContext db,
        IComprobantePdfService pdfService,
        ILogger<ComprobanteService> logger,
        TimeProvider? reloj = null)
    {
        _db = db;
        _pdfService = pdfService;
        _logger = logger;
        _reloj = reloj ?? TimeProvider.System;
    }

    public async Task<Comprobante> GenerarAsync(
        Guid eventoId,
        Guid viajeId,
        Guid clienteId,
        Guid? pagoId,
        MotivoComprobante motivo,
        decimal? montoTotal,
        string? moneda,
        CancellationToken ct = default)
    {
        var ahora = _reloj.Ahora();
        var comprobante = new Comprobante
        {
            EventoId = eventoId,
            ViajeId = viajeId,
            ClienteId = clienteId,
            PagoId = pagoId,
            Motivo = motivo,
            Estado = EstadoComprobante.PENDIENTE,
            MontoTotal = montoTotal,
            Moneda = moneda,
            CreadoEn = ahora
        };

        _db.Comprobantes.Add(comprobante);
        await _db.SaveChangesAsync(ct);

        try
        {
            comprobante.EmitidoEn = _reloj.Ahora();
            _pdfService.Generar(comprobante);

            comprobante.Estado = EstadoComprobante.GENERADO;
            comprobante.UrlPdf = $"/api/v1/comprobantes/{comprobante.Id}/pdf";
        }
        catch (Exception ex)
        {
            comprobante.EmitidoEn = null;
            comprobante.Estado = EstadoComprobante.ERROR;
            _logger.LogError(
                ex,
                "No se pudo generar el comprobante {ComprobanteId}",
                comprobante.Id);
        }

        comprobante.Version++;
        await _db.SaveChangesAsync(ct);
        return comprobante;
    }
}
