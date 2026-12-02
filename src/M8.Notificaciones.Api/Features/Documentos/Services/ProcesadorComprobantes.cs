using Microsoft.Extensions.Options;
using M8.Notificaciones.Api.Infrastructure.Http;

namespace M8.Notificaciones.Api.Features.Documentos.Services;

/// <summary>
/// Proceso en segundo plano que sondea comprobantes PENDIENTE y delega su generación
/// a <see cref="ServicioComprobantes"/> sin bloquear HTTP ni RabbitMQ (RNF-13).
/// </summary>
public sealed class ProcesadorComprobantes : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly OpcionesGeneracionComprobantes _opciones;
    private readonly TimeProvider _reloj;
    private readonly ILogger<ProcesadorComprobantes> _logger;

    public ProcesadorComprobantes(
        IServiceScopeFactory scopes,
        IOptions<OpcionesDocumentos> opciones,
        TimeProvider reloj,
        ILogger<ProcesadorComprobantes> logger)
    {
        _scopes = scopes;
        _opciones = opciones.Value.Generacion;
        _reloj = reloj;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opciones.Habilitado)
        {
            _logger.LogInformation("Procesador de comprobantes deshabilitado por configuración");
            return;
        }

        _logger.LogInformation(
            "Procesador de comprobantes iniciado (cada {Intervalo} ms, hasta {Max} intentos)",
            _opciones.IntervaloSondeoMs, _opciones.MaxIntentos);

        var espera = TimeSpan.FromMilliseconds(_opciones.IntervaloSondeoMs);
        while (!stoppingToken.IsCancellationRequested)
        {
            var hechos = 0;
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var servicio = scope.ServiceProvider.GetRequiredService<ServicioComprobantes>();
                hechos = await servicio.ProcesarPendientesAsync(_reloj.GetUtcNow(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ProblemasHttp.EsIndisponibilidad(ex))
                    _logger.LogWarning("Procesador de comprobantes: la base no está disponible; se reintenta en 5 s");
                else
                    _logger.LogError(ex, "Procesador de comprobantes: error inesperado; se reintenta en 5 s");
                espera = TimeSpan.FromSeconds(5);
            }

            if (hechos < _opciones.TamanoLote)
            {
                try { await Task.Delay(espera, _reloj, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }

            espera = TimeSpan.FromMilliseconds(_opciones.IntervaloSondeoMs);
        }
    }
}
