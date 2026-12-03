using System.Text.Json;
using M8.Notificaciones.Api.Features.Eventos.Dtos;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;

namespace M8.Notificaciones.Api.Features.Eventos;

/// <summary>
/// Traduce los eventos que publica M6 (Grupos 5 y 12) con su propio sobre
/// <c>EventEnvelope</c>, en inglés, al <see cref="EventoEntrada"/> de M8.
///
/// M6 publica en su exchange "m6.events" (topic, durable, compartido por los
/// Grupos 5 y 12) con routing keys trip.created/arrived/started/completed/cancelled,
/// y no cambia su formato. M8 enlaza su cola a ese exchange con trip.# y acepta
/// los dos formatos: si el mensaje trae "eventType" es de M6 y pasa por acá;
/// si no, es EventoEntrada.
///
/// Equivalencias (contrato de M6, componentes *Event y *Payload):
///   DriverArrived  → VIAJE_ARRIBO_CONDUCTOR
///   TripStarted    → VIAJE_INICIADO
///   TripCompleted  → VIAJE_FINALIZADO
///   TripCancelled  → VIAJE_CANCELADO (reason → detalle.motivo; "detail" no viaja
///                    por privacidad y, si llegara, se ignora)
///   TripCreated    → se ignora: el aviso de asignación lo manda M5 con VIAJE_ASIGNADO.
///
/// Destinatarios: payload.clientId (CLIENTE) y payload.driverId (CONDUCTOR), sin
/// contacto (M6 no lo tiene). El selector de canal los manda por PUSH.
/// </summary>
public static class AdaptadorEventosM6
{
    public enum Resultado
    {
        /// <summary>Se tradujo a un EventoEntrada.</summary>
        Traducido,
        /// <summary>Es un evento de M6 válido que no genera avisos (TripCreated).</summary>
        Ignorado,
        /// <summary>No respeta el contrato de M6.</summary>
        Invalido
    }

    public sealed record Traduccion(Resultado Resultado, EventoEntrada? Evento = null, string? Error = null);

    private static readonly Dictionary<string, TipoEvento> Tipos = new(StringComparer.Ordinal)
    {
        ["DriverArrived"] = TipoEvento.VIAJE_ARRIBO_CONDUCTOR,
        ["TripStarted"] = TipoEvento.VIAJE_INICIADO,
        ["TripCompleted"] = TipoEvento.VIAJE_FINALIZADO,
        ["TripCancelled"] = TipoEvento.VIAJE_CANCELADO,
    };

    private static readonly HashSet<string> Ignorados = new(StringComparer.Ordinal) { "TripCreated" };

    private static readonly Dictionary<string, string> Motivos = new(StringComparer.Ordinal)
    {
        ["CHANGE_OF_PLANS"] = "cambio de planes",
        ["EXCESSIVE_DELAY"] = "demora excesiva",
        ["DRIVER_NO_SHOW"] = "el conductor no se presentó",
        ["CLIENT_NO_SHOW"] = "el cliente no se presentó",
        ["VEHICLE_PROBLEM"] = "problema con el vehículo",
        ["ORIGIN_UNREACHABLE"] = "no se pudo llegar al origen",
        ["SECURITY_INCIDENT"] = "incidente de seguridad",
        ["ADMINISTRATIVE_BLOCK"] = "bloqueo administrativo",
        ["OTHER"] = "otro motivo",
    };

    /// <summary>¿El mensaje viene con el sobre de M6? (lo distingue "eventType", que EventoEntrada no tiene).</summary>
    public static bool EsSobreM6(JsonElement raiz) =>
        raiz.ValueKind == JsonValueKind.Object && raiz.TryGetProperty("eventType", out _);

    public static Traduccion Traducir(JsonElement raiz)
    {
        var eventType = Texto(raiz, "eventType");
        if (eventType is null) return Invalido("Falta 'eventType'.");
        if (Ignorados.Contains(eventType)) return new Traduccion(Resultado.Ignorado);
        if (!Tipos.TryGetValue(eventType, out var tipo)) return Invalido($"'eventType' desconocido: {eventType}.");

        var eventId = Uuid(raiz, "eventId");
        var tripId = Uuid(raiz, "tripId");
        var occurredAt = Fecha(raiz, "occurredAt");
        if (eventId is null) return Invalido("Falta 'eventId' o no es un UUID.");
        if (tripId is null) return Invalido("Falta 'tripId' o no es un UUID.");
        if (occurredAt is null) return Invalido("Falta 'occurredAt' o no es una fecha ISO 8601.");

        raiz.TryGetProperty("payload", out var payload);
        var clienteId = Uuid(payload, "clientId");
        var conductorId = Uuid(payload, "driverId");

        var destinatarios = new List<DestinatarioEntrada>();
        if (clienteId is not null) destinatarios.Add(new DestinatarioEntrada(clienteId, RolDestinatario.CLIENTE, null, null, null));
        if (conductorId is not null) destinatarios.Add(new DestinatarioEntrada(conductorId, RolDestinatario.CONDUCTOR, null, null, null));

        var detalle = new DetalleEventoEntrada(
            Origen: null,
            Destino: null,
            FechaProgramada: null,
            ZonaHoraria: null,
            TipoVehiculo: Vehiculo(Texto(payload, "vehicleType")),
            Motivo: tipo == TipoEvento.VIAJE_CANCELADO ? Motivo(payload) : null,
            Importe: null,
            ConductorId: conductorId);

        var evento = new EventoEntrada(
            EventoId: eventId,
            Tipo: tipo,
            Origen: ModuloOrigen.M6,
            OcurridoEn: occurredAt,
            ViajeId: tripId,
            ReservaId: null,
            PagoId: null,
            // Sin destinatarios el evento se registra igual y no genera avisos.
            Destinatarios: destinatarios.Count > 0 ? destinatarios : null,
            Detalle: detalle);

        return new Traduccion(Resultado.Traducido, evento);
    }

    private static Traduccion Invalido(string error) => new(Resultado.Invalido, Error: error);

    private static string? Motivo(JsonElement payload)
    {
        // Solo el código de motivo: el texto libre ("detail") no se usa por privacidad.
        var reason = Texto(payload, "reason");
        var motivo = reason is null ? null : Motivos.GetValueOrDefault(reason, reason);
        return motivo is { Length: > 500 } ? motivo[..500] : motivo;
    }

    private static TipoVehiculo? Vehiculo(string? vehicleType) => vehicleType switch
    {
        "CAR" => TipoVehiculo.AUTO,
        "MOTORCYCLE" => TipoVehiculo.MOTO,
        _ => null
    };

    private static string? Texto(JsonElement objeto, string propiedad) =>
        objeto.ValueKind == JsonValueKind.Object && objeto.TryGetProperty(propiedad, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static Guid? Uuid(JsonElement objeto, string propiedad) =>
        Guid.TryParse(Texto(objeto, propiedad), out var id) && id != Guid.Empty ? id : null;

    private static DateTimeOffset? Fecha(JsonElement objeto, string propiedad) =>
        DateTimeOffset.TryParse(Texto(objeto, propiedad), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var f) ? f : null;
}
