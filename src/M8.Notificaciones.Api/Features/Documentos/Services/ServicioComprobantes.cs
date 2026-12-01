using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Infrastructure.Observability;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Api.Infrastructure.Tiempo;

namespace M8.Notificaciones.Api.Features.Documentos.Services;

/// <summary>
/// Procesa comprobantes en estado PENDIENTE: fija EmitidoEn y UrlPdf, valida/genera el PDF
/// con QuestPDF y marca GENERADO, o pasa a ERROR tras agotar los reintentos configurados (RNF-13).
/// </summary>
public sealed class ServicioComprobantes
{
    private readonly M8DbContext _db;
    private readonly IComprobantePdfService _pdfService;
    private readonly OpcionesGeneracionComprobantes _opciones;
    private readonly ILogger<ServicioComprobantes> _logger;
    private readonly Telemetria? _telemetria;

    public ServicioComprobantes(
        M8DbContext db,
        IComprobantePdfService pdfService,
        IOptions<OpcionesDocumentos> opciones,
        ILogger<ServicioComprobantes> logger,
        Telemetria? telemetria = null)
    {
        _db = db;
        _pdfService = pdfService;
        _opciones = opciones.Value.Generacion;
        _logger = logger;
        _telemetria = telemetria;
    }

    /// <summary>Procesa un lote de comprobantes PENDIENTE. Devuelve cuántos se procesaron.</summary>
    public async Task<int> ProcesarPendientesAsync(DateTimeOffset ahora, CancellationToken ct)
    {
        ahora = Utc.Normalizar(ahora);
        var maxIntentos = Math.Max(1, _opciones.MaxIntentos);

        var pendientes = await _db.Comprobantes
            .Where(c => c.Estado == EstadoComprobante.PENDIENTE)
            .OrderBy(c => c.CreadoEn)
            .ThenBy(c => c.Id)
            .Take(_opciones.TamanoLote)
            .ToListAsync(ct);

        var procesados = 0;
        foreach (var comprobante in pendientes)
        {
            ct.ThrowIfCancellationRequested();
            if (await ProcesarUnoAsync(comprobante, ahora, maxIntentos, ct))
            {
                procesados++;
            }
        }

        return procesados;
    }

    private async Task<bool> ProcesarUnoAsync(
        Comprobante comprobante,
        DateTimeOffset ahora,
        int maxIntentos,
        CancellationToken ct)
    {
        using var span = Telemetria.Trazas.StartActivity("m8.comprobante.generar");
        var intento = comprobante.Version + 1;
        span?.SetTag("m8.reintentado", intento > 1);
        var urlPdf = $"/api/v1/comprobantes/{comprobante.Id}/pdf";
        bool exito;

        try
        {
            comprobante.EmitidoEn = ahora;
            comprobante.UrlPdf = urlPdf;

            var pdfBytes = _pdfService.Generar(comprobante);
            if (pdfBytes is null || pdfBytes.Length == 0)
            {
                throw new InvalidOperationException("El generador de PDF devolvió un documento vacío.");
            }

            exito = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            exito = false;
            comprobante.EmitidoEn = null;
            comprobante.UrlPdf = null;
            _logger.LogWarning(
                ex,
                "Error al generar el comprobante {ComprobanteId} en el intento {Intento}/{MaxIntentos}",
                comprobante.Id, intento, maxIntentos);
        }

        comprobante.Version = intento;
        if (exito)
        {
            comprobante.Estado = EstadoComprobante.GENERADO;
        }
        else if (intento >= maxIntentos)
        {
            comprobante.Estado = EstadoComprobante.ERROR;
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Otra instancia procesó este comprobante en paralelo.
            _db.Entry(comprobante).State = EntityState.Detached;
            span?.SetTag("m8.resultado", "conflicto");
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            span?.SetTag("m8.resultado", "error_persistencia");
            _telemetria?.Logs.LogError("Comprobantes: no se pudo persistir el resultado");
            throw;
        }

        if (exito)
        {
            span?.SetTag("m8.resultado", "generado");
            Telemetria.ComprobanteFinalizado(generado: true, reintentado: intento > 1);
            _logger.LogInformation(
                "Comprobante {ComprobanteId} generado correctamente (motivo {Motivo})",
                comprobante.Id, comprobante.Motivo);
        }
        else
        {
            var esErrorFinal = comprobante.Estado == EstadoComprobante.ERROR;
            span?.SetStatus(ActivityStatusCode.Error);
            span?.SetTag("m8.resultado", esErrorFinal ? "error" : "pendiente");
            _telemetria?.Logs.LogWarning("Comprobantes: generación fallida; estado {Estado}", comprobante.Estado);

            if (esErrorFinal)
            {
                Telemetria.ComprobanteFinalizado(generado: false, reintentado: intento > 1);
                _logger.LogError(
                    "Comprobante {ComprobanteId} marcado en ERROR tras {Intentos} intentos fallidos",
                    comprobante.Id, intento);
            }
        }

        return true;
    }
}
