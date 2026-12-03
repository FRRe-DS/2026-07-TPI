namespace M8.Notificaciones.Api.Infrastructure.Mensajeria;

/// <summary>
/// Sección "RabbitMQ". Host, puerto y credenciales vienen del .env (RNF-06).
/// La topología está documentada en docs/CATALOGO_EVENTOS.md.
/// </summary>
public sealed class OpcionesRabbitMq
{
    public const string Seccion = "RabbitMQ";

    /// <summary>Si es false no se conecta (por ejemplo, en los tests unitarios).</summary>
    public bool Habilitado { get; set; } = true;

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";

    /// <summary>Exchange (topic) común donde M5, M6, M7 y M9 publican sus hitos.</summary>
    public string Exchange { get; set; } = "movilidad.eventos";

    /// <summary>Cola propia de M8.</summary>
    public string Cola { get; set; } = "m8.eventos";

    /// <summary>Exchange y cola donde terminan los mensajes que no se pueden procesar.</summary>
    public string ExchangeErrores { get; set; } = "m8.eventos.dlx";
    public string ColaErrores { get; set; } = "m8.eventos.dlq";

    /// <summary>
    /// Claves de enrutamiento que escucha M8 en <see cref="Exchange"/>. Null = las de
    /// <see cref="ClavesPorDefecto"/>: las del catálogo común (viaje, reserva, pago,
    /// reintegro, solicitud, busqueda, liquidacion).
    /// </summary>
    public string[]? ClavesEnrutamiento { get; set; }

    /// <summary>
    /// Exchanges de otros módulos (topic, durable) a los que M8 también enlaza su cola,
    /// con sus claves. Null = <see cref="ExchangesExternosPorDefecto"/>: "m6.events" con
    /// "trip.#", donde publican los dos M6 (Grupos 5 y 12) su sobre EventEnvelope.
    /// </summary>
    public Dictionary<string, string[]>? ExchangesExternos { get; set; }

    /// <summary>Cuántos mensajes sin confirmar puede tener M8 a la vez.</summary>
    public ushort Prefetch { get; set; } = 10;

    /// <summary>Reentregas máximas de un mensaje que falla por un error transitorio antes de ir a la cola de errores.</summary>
    public int LimiteEntregas { get; set; } = 5;

    public static readonly string[] ClavesPorDefecto =
    {
        "viaje.#", "reserva.#", "pago.#", "reintegro.#", "solicitud.#", "busqueda.#", "liquidacion.#"
    };

    public static readonly IReadOnlyDictionary<string, string[]> ExchangesExternosPorDefecto =
        new Dictionary<string, string[]> { ["m6.events"] = new[] { "trip.#" } };

    public string[] Claves() => ClavesEnrutamiento is { Length: > 0 } c ? c : ClavesPorDefecto;

    /// <summary>Todos los enlaces de la cola de M8: (exchange, clave).</summary>
    public IEnumerable<(string Exchange, string Clave)> Enlaces()
    {
        foreach (var clave in Claves()) yield return (Exchange, clave);
        var externos = ExchangesExternos ?? (IReadOnlyDictionary<string, string[]>)ExchangesExternosPorDefecto;
        foreach (var (exchange, claves) in externos)
            foreach (var clave in claves)
                yield return (exchange, clave);
    }
}
