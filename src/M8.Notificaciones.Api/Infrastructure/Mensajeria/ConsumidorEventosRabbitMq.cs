using System.Diagnostics;
using System.Text.Json;
using M8.Notificaciones.Api.Infrastructure.Observability;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using M8.Notificaciones.Api.Features.Eventos;
using M8.Notificaciones.Api.Features.Eventos.Dtos;
using M8.Notificaciones.Api.Infrastructure.Http;

namespace M8.Notificaciones.Api.Infrastructure.Mensajeria;

/// <summary>
/// Consumo asíncrono de eventos desde RabbitMQ (RF-8.8, RNF-10).
///
/// Topología que declara al arrancar (idempotente: si ya existe, no cambia nada):
///   exchange "movilidad.eventos" (topic, durable)
///     └─ binding viaje.# / reserva.# / pago.# / reintegro.# / solicitud.# /
///        busqueda.# / liquidacion.#
///         └─ cola "m8.eventos" (quorum, durable, x-delivery-limit)
///   exchange "m6.events" (topic, durable; lo comparten los dos M6, Grupos 5 y 12)
///     └─ binding trip.#  (sobre EventEnvelope de M6, ver AdaptadorEventosM6)
///         └─ la misma cola "m8.eventos"
///              └─ dead-letter → exchange "m8.eventos.dlx" → cola "m8.eventos.dlq"
///
/// Qué hace con cada mensaje (confirmación manual, nunca autoAck):
///   - Evento nuevo o repetido (mismo eventoId y cuerpo)  → ack.
///   - JSON inválido, no cumple el contrato o eventoId
///     reutilizado con otro cuerpo                        → nack sin reencolar → DLQ.
///     Reintentarlo no lo arreglaría ("mensaje venenoso").
///   - Error transitorio (base caída)                     → espera y nack con reencolado.
///     La cola quorum cuenta las entregas: pasado el límite va a la DLQ, así
///     que nunca queda dando vueltas para siempre (RNF-13).
///
/// La idempotencia la da la ingesta (bandeja de entrada por eventoId): RabbitMQ
/// entrega "al menos una vez" y un mensaje puede llegar dos veces sin duplicar avisos.
///
/// Si RabbitMQ no está disponible, reintenta conectarse con espera creciente
/// (hasta 30 s) sin tumbar la API: el endpoint HTTP sigue funcionando.
/// </summary>
public sealed class ConsumidorEventosRabbitMq : BackgroundService
{
    public const string Via = "RABBITMQ";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopes;
    private readonly OpcionesRabbitMq _opciones;
    private readonly ILogger<ConsumidorEventosRabbitMq> _logger;
    private readonly Telemetria? _telemetria;

    public ConsumidorEventosRabbitMq(IServiceScopeFactory scopes, IOptions<OpcionesRabbitMq> opciones,
        ILogger<ConsumidorEventosRabbitMq> logger, Telemetria? telemetria = null)
    {
        _scopes = scopes;
        _opciones = opciones.Value;
        _logger = logger;
        _telemetria = telemetria;
    }

    /// <summary>true cuando la conexión y el consumidor están activos (lo usan los tests de integración).</summary>
    public bool Conectado { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opciones.Habilitado)
        {
            _logger.LogInformation("Consumidor de RabbitMQ deshabilitado por configuración");
            return;
        }

        var espera = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumirAsync(stoppingToken);
                espera = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Conectado = false;
                _logger.LogWarning("RabbitMQ no disponible ({Error}); se reintenta en {Segundos} s", ex.Message, espera.TotalSeconds);
                try { await Task.Delay(espera, stoppingToken); }
                catch (OperationCanceledException) { break; }
                espera = TimeSpan.FromSeconds(Math.Min(espera.TotalSeconds * 2, 30));
            }
        }
        Conectado = false;
    }

    private async Task ConsumirAsync(CancellationToken ct)
    {
        var fabrica = new ConnectionFactory
        {
            HostName = _opciones.Host,
            Port = _opciones.Port,
            UserName = _opciones.User,
            Password = _opciones.Password,
            VirtualHost = _opciones.VirtualHost,
            ClientProvidedName = "m8-notificaciones",
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10),
            AutomaticRecoveryEnabled = false // la reconexión la maneja el bucle de ExecuteAsync
        };

        await using var conexion = await fabrica.CreateConnectionAsync(ct);
        await using var canal = await conexion.CreateChannelAsync(cancellationToken: ct);

        await DeclararTopologiaAsync(canal, _opciones, ct);
        await canal.BasicQosAsync(0, _opciones.Prefetch, false, ct);

        var cerrado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        conexion.ConnectionShutdownAsync += (_, _) =>
        {
            cerrado.TrySetResult();
            return Task.CompletedTask;
        };

        var consumidor = new AsyncEventingBasicConsumer(canal);
        consumidor.ReceivedAsync += (_, entrega) => ProcesarEntregaAsync(canal, entrega, ct);
        await canal.BasicConsumeAsync(_opciones.Cola, autoAck: false, consumer: consumidor, cancellationToken: ct);

        Conectado = true;
        _logger.LogInformation("Escuchando la cola {Cola} (enlaces {Enlaces})",
            _opciones.Cola, string.Join(", ", _opciones.Enlaces().Select(e => $"{e.Exchange}:{e.Clave}")));

        // Queda acá hasta que se apague la API o se corte la conexión.
        await Task.WhenAny(cerrado.Task, Task.Delay(Timeout.Infinite, ct));
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("Se cerró la conexión con RabbitMQ.");
    }

    public static async Task DeclararTopologiaAsync(IChannel canal, OpcionesRabbitMq o, CancellationToken ct)
    {
        // Declarar es idempotente si coincide el tipo (topic, durable): así M8 arranca
        // aunque el módulo que publica todavía no haya creado su exchange.
        foreach (var exchange in o.Enlaces().Select(e => e.Exchange).Distinct())
        {
            await canal.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);
        }
        await canal.ExchangeDeclareAsync(o.ExchangeErrores, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: ct);
        await canal.QueueDeclareAsync(o.ColaErrores, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await canal.QueueBindAsync(o.ColaErrores, o.ExchangeErrores, routingKey: "", cancellationToken: ct);

        var argumentos = new Dictionary<string, object?>
        {
            ["x-queue-type"] = "quorum",
            ["x-delivery-limit"] = o.LimiteEntregas,
            ["x-dead-letter-exchange"] = o.ExchangeErrores
        };
        await canal.QueueDeclareAsync(o.Cola, durable: true, exclusive: false, autoDelete: false, arguments: argumentos, cancellationToken: ct);
        foreach (var (exchange, clave) in o.Enlaces())
        {
            await canal.QueueBindAsync(o.Cola, exchange, clave, cancellationToken: ct);
        }
    }

    private async Task ProcesarEntregaAsync(IChannel canal, BasicDeliverEventArgs entrega, CancellationToken ct)
    {
        using var span = Telemetria.ContinuarRabbit(entrega.BasicProperties.Headers);
        var correlacion = entrega.BasicProperties.CorrelationId;
        var requestId = RequestIdMiddleware.EsValido(correlacion) ? correlacion! : RequestIdMiddleware.Generar();

        using var scopeLog = _logger.BeginScope(new Dictionary<string, object>
        {
            ["RequestId"] = requestId,
            ["RoutingKey"] = entrega.RoutingKey
        });

        EventoEntrada? evento;
        try
        {
            using var documento = JsonDocument.Parse(entrega.Body);
            if (AdaptadorEventosM6.EsSobreM6(documento.RootElement))
            {
                // Evento de M6 con su sobre en inglés (EventEnvelope): se traduce.
                var traduccion = AdaptadorEventosM6.Traducir(documento.RootElement);
                switch (traduccion.Resultado)
                {
                    case AdaptadorEventosM6.Resultado.Ignorado:
                        _logger.LogInformation("Evento de M6 sin aviso asociado ({RoutingKey}): se confirma sin procesar", entrega.RoutingKey);
                        await canal.BasicAckAsync(entrega.DeliveryTag, multiple: false, ct);
                        return;
                    case AdaptadorEventosM6.Resultado.Invalido:
                        span?.SetStatus(ActivityStatusCode.Error);
                        _telemetria?.Logs.LogWarning("RabbitMQ: evento de M6 inválido");
                        _logger.LogWarning("Evento de M6 descartado a la cola de errores: {Error}", traduccion.Error);
                        await canal.BasicNackAsync(entrega.DeliveryTag, multiple: false, requeue: false, ct);
                        return;
                }
                evento = traduccion.Evento;
            }
            else
            {
                evento = documento.RootElement.Deserialize<EventoEntrada>(Json);
            }
        }
        catch (JsonException)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            _telemetria?.Logs.LogWarning("RabbitMQ: JSON inválido");
            _logger.LogWarning("Mensaje descartado a la cola de errores: JSON inválido");
            await canal.BasicNackAsync(entrega.DeliveryTag, multiple: false, requeue: false, ct);
            return;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var ingesta = scope.ServiceProvider.GetRequiredService<IngestaEventos>();
            var resultado = await ingesta.ProcesarAsync(evento, Via, ct, entrega.BasicProperties.AppId);

            switch (resultado.Estado)
            {
                case EstadoIngesta.Registrado:
                case EstadoIngesta.Duplicado:
                    await canal.BasicAckAsync(entrega.DeliveryTag, multiple: false, ct);
                    break;
                default:
                    span?.SetStatus(ActivityStatusCode.Error);
                    _telemetria?.Logs.LogWarning("RabbitMQ: evento rechazado ({Estado})", resultado.Estado);
                    _logger.LogWarning("Evento {EventoId} descartado a la cola de errores ({Estado})", evento?.EventoId, resultado.Estado);
                    await canal.BasicNackAsync(entrega.DeliveryTag, multiple: false, requeue: false, ct);
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Se está apagando la API: el mensaje sin confirmar vuelve a la cola solo.
        }
        catch (Exception)
        {
            span?.SetStatus(ActivityStatusCode.Error);
            _telemetria?.Logs.LogWarning("RabbitMQ: error transitorio; se reencola");
            _logger.LogWarning("Error transitorio procesando el evento {EventoId}; se reencola", evento?.EventoId);
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { }
            await canal.BasicNackAsync(entrega.DeliveryTag, multiple: false, requeue: true, CancellationToken.None);
        }
    }

    /// <summary>Clave de enrutamiento sugerida para un tipo: VIAJE_ASIGNADO → viaje.asignado.</summary>
    public static string ClaveDe(string tipo)
    {
        var partes = tipo.ToLowerInvariant().Split('_', 2);
        return partes.Length == 2 ? $"{partes[0]}.{partes[1].Replace('_', '.')}" : partes[0];
    }
}
