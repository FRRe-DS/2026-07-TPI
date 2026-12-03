using System.Text.Json;
using M8.Notificaciones.Api.Features.Eventos;
using M8.Notificaciones.Api.Features.Eventos.Dtos;
using M8.Notificaciones.Api.Features.Notificaciones;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;
using M8.Notificaciones.Api.Features.Notificaciones.Entities;
using M8.Notificaciones.Api.Features.Notificaciones.Servicios;
using M8.Notificaciones.Api.Infrastructure.Mensajeria;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;

namespace M8.Notificaciones.Tests.Notificaciones;

/// <summary>
/// Acuerdos del catálogo común de eventos con M5, M6, M7 y M9 (respuestas del
/// documento compartido, diciembre 2026).
/// </summary>
public class CatalogoComunTests
{
    private static readonly IReadOnlyDictionary<Guid, ContactoDestinatario> SinContactos = new Dictionary<Guid, ContactoDestinatario>();

    private static EventoEntrada DeSolicitud(TipoEvento tipo, Guid? solicitudId) =>
        new(Guid.NewGuid(), tipo, ModuloOrigen.M5, Eventos.Momento, null, null, null,
            new[] { Eventos.Cliente(email: null, canales: new[] { Canal.PUSH, Canal.EMAIL }) }, null, solicitudId);

    // ------------------------- M5: solicitudId -------------------------

    [Fact]
    public void Viaje_solicitado_solo_con_solicitudId_es_valido_y_se_referencia_a_la_solicitud()
    {
        var solicitudId = Guid.NewGuid();
        var e = DeSolicitud(TipoEvento.VIAJE_SOLICITADO, solicitudId);

        Assert.Empty(ValidadorEvento.Validar(e));
        Assert.Equal((TipoReferencia.SOLICITUD, solicitudId), FabricaNotificaciones.Referencia(e));
    }

    [Fact]
    public void Viaje_solicitado_sin_viaje_ni_solicitud_es_invalido()
    {
        var e = DeSolicitud(TipoEvento.VIAJE_SOLICITADO, null) with { ReservaId = Guid.NewGuid() };
        Assert.Contains(ValidadorEvento.Validar(e), x => x.Contains("'solicitudId' o 'viajeId'"));
    }

    [Theory]
    [InlineData(TipoEvento.SOLICITUD_CANCELADA)]
    [InlineData(TipoEvento.BUSQUEDA_SIN_CONDUCTOR)]
    public void Eventos_de_solicitud_exigen_solicitudId(TipoEvento tipo)
    {
        Assert.Empty(ValidadorEvento.Validar(DeSolicitud(tipo, Guid.NewGuid())));
        var sinSolicitud = DeSolicitud(tipo, null) with { ViajeId = Guid.NewGuid() };
        Assert.Contains(ValidadorEvento.Validar(sinSolicitud), x => x.Contains("requiere 'solicitudId'"));
    }

    [Fact]
    public void M5_sin_email_avisa_por_push()
    {
        var e = DeSolicitud(TipoEvento.BUSQUEDA_SIN_CONDUCTOR, Guid.NewGuid());
        var n = Assert.Single(new FabricaNotificaciones(new OpcionesNotificaciones()).DesdeEvento(e, SinContactos, Eventos.Momento));

        Assert.Equal(Canal.PUSH, n.Canal);
        Assert.Equal(EstadoNotificacion.PENDIENTE, n.Estado);
        Assert.Equal(TipoReferencia.SOLICITUD, n.ReferenciaTipo);
    }

    [Fact]
    public void Un_evento_sin_solicitudId_serializa_igual_que_antes_para_no_cambiar_el_hash()
    {
        var json = JsonSerializer.Serialize(Eventos.Viaje(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("solicitudId", json);
    }

    // ------------------------- M7: cargo de reserva, PAGO_FALLIDO, LIQUIDACION -------------------------

    [Fact]
    public void Pago_de_una_reserva_sin_viaje_es_valido()
    {
        var cargo = Eventos.Pago() with { ViajeId = null, ReservaId = Guid.NewGuid() };
        Assert.Empty(ValidadorEvento.Validar(cargo));
        Assert.Equal(TipoReferencia.PAGO, FabricaNotificaciones.Referencia(cargo).Item1);
    }

    [Fact]
    public void Pago_fallido_se_valida_como_un_pago_y_avisa_al_cliente()
    {
        var e = Eventos.Pago() with { Tipo = TipoEvento.PAGO_FALLIDO };
        Assert.Empty(ValidadorEvento.Validar(e));

        var (asunto, mensaje) = PlantillasMensajes.Redactar(TipoEvento.PAGO_FALLIDO, RolDestinatario.CLIENTE, e.Detalle);
        Assert.Contains("No pudimos cobrar", asunto);
        Assert.Contains("medio de pago", mensaje);
    }

    [Fact]
    public void Liquidacion_transferida_solo_exige_pagoId()
    {
        var e = new EventoEntrada(Guid.NewGuid(), TipoEvento.LIQUIDACION_TRANSFERIDA, ModuloOrigen.M7, Eventos.Momento,
            null, null, Guid.NewGuid(), new[] { Eventos.Conductor() },
            new DetalleEventoEntrada(null, null, null, null, null, null, new ImporteEntrada(25000m, "ARS"), null));
        Assert.Empty(ValidadorEvento.Validar(e));
        Assert.Contains(ValidadorEvento.Validar(e with { PagoId = null }), x => x.Contains("requiere 'pagoId'"));
    }

    // ------------------------- M9: RESERVA_CREADA sin aviso -------------------------

    [Fact]
    public void Reserva_creada_no_genera_aviso_por_defecto_pero_confirmada_si()
    {
        var fabrica = new FabricaNotificaciones(new OpcionesNotificaciones());
        Assert.Empty(fabrica.DesdeEvento(Eventos.Reserva(TipoEvento.RESERVA_CREADA), SinContactos, Eventos.Momento));
        Assert.Single(fabrica.DesdeEvento(Eventos.Reserva(TipoEvento.RESERVA_CONFIRMADA), SinContactos, Eventos.Momento));
    }

    [Fact]
    public void Los_tipos_sin_aviso_se_pueden_configurar()
    {
        var fabrica = new FabricaNotificaciones(new OpcionesNotificaciones { TiposSinAviso = new[] { TipoEvento.RESERVA_RECORDATORIO } });
        Assert.Single(fabrica.DesdeEvento(Eventos.Reserva(TipoEvento.RESERVA_CREADA), SinContactos, Eventos.Momento));
        Assert.Empty(fabrica.DesdeEvento(Eventos.Reserva(TipoEvento.RESERVA_RECORDATORIO), SinContactos, Eventos.Momento));
    }

    // ------------------------- M6: sobre en inglés -------------------------

    private static JsonElement SobreM6(string eventType, string payload, string? tripId = null) =>
        JsonDocument.Parse($$"""
            {
              "eventId": "6f1c2a9e-7b4d-4e21-9c55-0a6e8f2d1b34",
              "eventType": "{{eventType}}",
              "eventVersion": 1,
              "occurredAt": "2026-11-26T15:00:00Z",
              "tripId": "{{tripId ?? "5a6b7c8d-9e0f-4a1b-8c2d-3e4f5a6b7c8d"}}",
              "payload": {{payload}}
            }
            """).RootElement;

    private const string Partes = """{ "clientId": "b7d3e1a2-4c5f-4a8b-9e6d-2f1c3a5b7d90", "driverId": "c1d2e3f4-a5b6-4c7d-8e9f-0a1b2c3d4e5f" }""";

    [Theory]
    [InlineData("DriverArrived", TipoEvento.VIAJE_ARRIBO_CONDUCTOR)]
    [InlineData("TripStarted", TipoEvento.VIAJE_INICIADO)]
    [InlineData("TripCompleted", TipoEvento.VIAJE_FINALIZADO)]
    public void Traduce_los_eventos_de_M6(string eventType, TipoEvento esperado)
    {
        var raiz = SobreM6(eventType, Partes);
        Assert.True(AdaptadorEventosM6.EsSobreM6(raiz));

        var t = AdaptadorEventosM6.Traducir(raiz);
        Assert.Equal(AdaptadorEventosM6.Resultado.Traducido, t.Resultado);
        var e = t.Evento!;
        Assert.Equal(esperado, e.Tipo);
        Assert.Equal(ModuloOrigen.M6, e.Origen);
        Assert.Equal(Guid.Parse("5a6b7c8d-9e0f-4a1b-8c2d-3e4f5a6b7c8d"), e.ViajeId);
        Assert.Equal(new[] { RolDestinatario.CLIENTE, RolDestinatario.CONDUCTOR }, e.Destinatarios!.Select(d => d.Rol!.Value));
        Assert.Empty(ValidadorEvento.Validar(e));
    }

    [Fact]
    public void La_cancelacion_de_M6_lleva_el_motivo_en_castellano()
    {
        var payload = """
            { "requestId": "11111111-2222-4333-8444-555555555555", "clientId": "b7d3e1a2-4c5f-4a8b-9e6d-2f1c3a5b7d90",
              "driverId": "c1d2e3f4-a5b6-4c7d-8e9f-0a1b2c3d4e5f", "cancelledBy": "CLIENT", "reason": "EXCESSIVE_DELAY",
              "detail": "tardó 20 minutos", "previousState": "ASSIGNED", "requiresRedispatch": false, "secondsSinceCreation": 1200 }
            """;
        var e = AdaptadorEventosM6.Traducir(SobreM6("TripCancelled", payload)).Evento!;

        Assert.Equal(TipoEvento.VIAJE_CANCELADO, e.Tipo);
        // "detail" no se usa aunque llegue: el texto libre no viaja por privacidad.
        Assert.Equal("demora excesiva", e.Detalle!.Motivo);
    }

    [Fact]
    public void TripCreated_se_ignora_porque_la_asignacion_la_avisa_M5()
    {
        Assert.Equal(AdaptadorEventosM6.Resultado.Ignorado, AdaptadorEventosM6.Traducir(SobreM6("TripCreated", Partes)).Resultado);
    }

    [Theory]
    [InlineData("TripTeleported", null)]
    [InlineData("TripStarted", "no-es-uuid")]
    public void Un_sobre_de_M6_invalido_va_a_la_cola_de_errores(string eventType, string? tripId)
    {
        var t = AdaptadorEventosM6.Traducir(SobreM6(eventType, Partes, tripId));
        Assert.Equal(AdaptadorEventosM6.Resultado.Invalido, t.Resultado);
        Assert.NotNull(t.Error);
    }

    [Fact]
    public void El_mismo_evento_de_M6_se_traduce_siempre_igual_para_la_idempotencia()
    {
        var opciones = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var a = JsonSerializer.Serialize(AdaptadorEventosM6.Traducir(SobreM6("TripStarted", Partes)).Evento, opciones);
        var b = JsonSerializer.Serialize(AdaptadorEventosM6.Traducir(SobreM6("TripStarted", Partes)).Evento, opciones);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Un_EventoEntrada_no_se_confunde_con_un_sobre_de_M6()
    {
        var json = JsonSerializer.Serialize(Eventos.Viaje(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(AdaptadorEventosM6.EsSobreM6(JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public void M8_escucha_las_claves_nuevas()
    {
        var opciones = new OpcionesRabbitMq();
        var claves = opciones.Claves();
        foreach (var clave in new[] { "solicitud.#", "busqueda.#", "liquidacion.#" })
            Assert.Contains(clave, claves);
        Assert.DoesNotContain("trips.#", claves);
        // Los eventos de M6 llegan por su propio exchange, no por movilidad.eventos.
        Assert.Contains(("m6.events", "trip.#"), opciones.Enlaces());
        Assert.DoesNotContain(("movilidad.eventos", "trip.#"), opciones.Enlaces());
        Assert.Equal("busqueda.sin.conductor", ConsumidorEventosRabbitMq.ClaveDe("BUSQUEDA_SIN_CONDUCTOR"));
    }
}
