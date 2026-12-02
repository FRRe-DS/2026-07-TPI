using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuestPDF.Infrastructure;
using M8.Notificaciones.Api.Features.Documentos;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Api.Features.Eventos;
using M8.Notificaciones.Api.Features.Eventos.Dtos;
using M8.Notificaciones.Api.Features.Notificaciones;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using M8.Notificaciones.Tests.Observability;
using M8.Notificaciones.Tests.Viajes;

namespace M8.Notificaciones.Tests.Documentos;

[Collection(nameof(MedicionesTests))]
public sealed class ComprobantesGeneracionTests
{
    static ComprobantesGeneracionTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    [Theory]
    [InlineData(TipoEvento.PAGO_CAPTURADO, MotivoComprobante.PAGO)]
    [InlineData(TipoEvento.REINTEGRO_REGISTRADO, MotivoComprobante.REINTEGRO)]
    [InlineData(TipoEvento.VIAJE_FINALIZADO, MotivoComprobante.FINALIZACION_VIAJE)]
    public void FabricaComprobantes_crea_comprobante_pendiente_para_los_tres_eventos(
        TipoEvento tipo, MotivoComprobante motivoEsperado)
    {
        var clienteId = Guid.NewGuid();
        var viajeId = Guid.NewGuid();
        var pagoId = tipo == TipoEvento.VIAJE_FINALIZADO ? (Guid?)null : Guid.NewGuid();
        var evento = new EventoEntrada(
            EventoId: Guid.NewGuid(),
            Tipo: tipo,
            Origen: tipo == TipoEvento.VIAJE_FINALIZADO ? ModuloOrigen.M6 : ModuloOrigen.M7,
            OcurridoEn: Eventos.Momento,
            ViajeId: viajeId,
            ReservaId: null,
            PagoId: pagoId,
            Destinatarios: [new DestinatarioEntrada(clienteId, RolDestinatario.CLIENTE, "cli@test.com", null, [Canal.EMAIL])],
            Detalle: new DetalleEventoEntrada("Origen", "Destino", null, null, null, null, new ImporteEntrada(4500.50m, "ars"), null));

        var comprobante = FabricaComprobantes.DesdeEvento(evento, Eventos.Momento);

        Assert.NotNull(comprobante);
        Assert.Equal(evento.EventoId, comprobante!.EventoId);
        Assert.Equal(viajeId, comprobante.ViajeId);
        Assert.Equal(clienteId, comprobante.ClienteId);
        Assert.Equal(pagoId, comprobante.PagoId);
        Assert.Equal(motivoEsperado, comprobante.Motivo);
        Assert.Equal(EstadoComprobante.PENDIENTE, comprobante.Estado);
        Assert.Equal(4500.50m, comprobante.MontoTotal);
        Assert.Equal("ARS", comprobante.Moneda);
        Assert.Null(comprobante.EmitidoEn);
        Assert.Null(comprobante.UrlPdf);
    }

    [Fact]
    public void FabricaComprobantes_no_crea_comprobante_sin_cliente_ni_para_viaje_finalizado_si_ya_existe()
    {
        var sinCliente = Eventos.Viaje(
            tipo: TipoEvento.VIAJE_FINALIZADO,
            destinatarios: new DestinatarioEntrada(Guid.NewGuid(), RolDestinatario.CONDUCTOR, "cond@test.com", null, [Canal.EMAIL]));

        Assert.Null(FabricaComprobantes.DesdeEvento(sinCliente, Eventos.Momento));

        var viajeFinalizado = Eventos.Viaje(tipo: TipoEvento.VIAJE_FINALIZADO);
        Assert.Null(FabricaComprobantes.DesdeEvento(viajeFinalizado, Eventos.Momento, existeComprobanteParaViaje: true));

        var otroEvento = Eventos.Viaje(tipo: TipoEvento.VIAJE_ASIGNADO);
        Assert.Null(FabricaComprobantes.DesdeEvento(otroEvento, Eventos.Momento));
    }

    [Fact]
    public async Task IngestaEventos_crea_comprobante_atomico_sin_duplicar_y_respeta_regla_de_viaje_finalizado()
    {
        await using var db = TestDb.Crear();
        var reloj = new RelojFijo(Eventos.Momento);
        var ingesta = new IngestaEventos(db, Options.Create(new OpcionesNotificaciones()), [], reloj, NullLogger<IngestaEventos>.Instance);

        var viaje1 = Guid.NewGuid();
        var cliente1 = Guid.NewGuid();
        var pago = Eventos.Pago(Eventos.Cliente(id: cliente1)) with { ViajeId = viaje1 };

        // Primer evento PAGO_CAPTURADO crea 1 comprobante PENDIENTE.
        var r1 = await ingesta.ProcesarAsync(pago, "HTTP", default);
        Assert.Equal(EstadoIngesta.Registrado, r1.Estado);

        // Reintento por RabbitMQ con el mismo eventoId es duplicado y no duplica el comprobante.
        var r2 = await ingesta.ProcesarAsync(pago, "RABBITMQ", default);
        Assert.Equal(EstadoIngesta.Duplicado, r2.Estado);

        // VIAJE_FINALIZADO posterior del mismo viaje NO crea un segundo comprobante.
        var finPosterior = Eventos.Viaje(
            tipo: TipoEvento.VIAJE_FINALIZADO,
            viajeId: viaje1,
            destinatarios: Eventos.Cliente(id: cliente1));
        Assert.Equal(EstadoIngesta.Registrado, (await ingesta.ProcesarAsync(finPosterior, "HTTP", default)).Estado);

        var comprobantesViaje1 = await db.Comprobantes.Where(c => c.ViajeId == viaje1).ToListAsync();
        var unico = Assert.Single(comprobantesViaje1);
        Assert.Equal(MotivoComprobante.PAGO, unico.Motivo);
        Assert.Equal(EstadoComprobante.PENDIENTE, unico.Estado);
        Assert.Equal(pago.EventoId, unico.EventoId);

        // En otro viaje: VIAJE_FINALIZADO primero -> crea FINALIZACION_VIAJE; luego PAGO_CAPTURADO -> emite PAGO.
        var viaje2 = Guid.NewGuid();
        var finPrimero = Eventos.Viaje(
            tipo: TipoEvento.VIAJE_FINALIZADO,
            viajeId: viaje2,
            destinatarios: Eventos.Cliente(id: cliente1));
        var pagoDespues = Eventos.Pago(Eventos.Cliente(id: cliente1)) with { ViajeId = viaje2 };

        Assert.Equal(EstadoIngesta.Registrado, (await ingesta.ProcesarAsync(finPrimero, "HTTP", default)).Estado);
        Assert.Equal(EstadoIngesta.Registrado, (await ingesta.ProcesarAsync(pagoDespues, "RABBITMQ", default)).Estado);

        var motivosViaje2 = await db.Comprobantes
            .Where(c => c.ViajeId == viaje2)
            .OrderBy(c => c.CreadoEn)
            .Select(c => c.Motivo)
            .ToListAsync();
        Assert.Equal([MotivoComprobante.FINALIZACION_VIAJE, MotivoComprobante.PAGO], motivosViaje2);
    }

    [Fact]
    public async Task ServicioComprobantes_reintenta_fallos_transitorios_y_marca_ERROR_al_agotar_intentos()
    {
        await using var db = TestDb.Crear();
        var ahora = Eventos.Momento;
        var compRecuperable = new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            Motivo = MotivoComprobante.PAGO,
            Estado = EstadoComprobante.PENDIENTE,
            MontoTotal = 1000m,
            Moneda = "ARS",
            CreadoEn = ahora
        };
        var compSiempreFalla = new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            Motivo = MotivoComprobante.REINTEGRO,
            Estado = EstadoComprobante.PENDIENTE,
            MontoTotal = 500m,
            Moneda = "ARS",
            CreadoEn = ahora.AddSeconds(1)
        };
        db.Comprobantes.AddRange(compRecuperable, compSiempreFalla);
        await db.SaveChangesAsync();

        var intentosPorId = new Dictionary<Guid, int>();
        var pdfFalso = new PdfProgramable(c =>
        {
            intentosPorId[c.Id] = intentosPorId.GetValueOrDefault(c.Id) + 1;
            if (c.Id == compSiempreFalla.Id) throw new InvalidOperationException("Fallo permanente");
            if (intentosPorId[c.Id] < 3) throw new InvalidOperationException("Fallo transitorio");
            return Encoding.ASCII.GetBytes("%PDF-1.4 mock");
        });

        var opciones = Options.Create(new OpcionesDocumentos
        {
            Generacion = new OpcionesGeneracionComprobantes { MaxIntentos = 3, TamanoLote = 10 }
        });
        var servicio = new ServicioComprobantes(db, pdfFalso, opciones, NullLogger<ServicioComprobantes>.Instance);

        // Intento 1: ambos fallan y siguen PENDIENTE
        Assert.Equal(2, await servicio.ProcesarPendientesAsync(ahora.AddSeconds(5), default));
        Assert.Equal(EstadoComprobante.PENDIENTE, (await db.Comprobantes.FindAsync(compRecuperable.Id))!.Estado);
        Assert.Equal(EstadoComprobante.PENDIENTE, (await db.Comprobantes.FindAsync(compSiempreFalla.Id))!.Estado);

        // Intento 2: ambos fallan y siguen PENDIENTE
        Assert.Equal(2, await servicio.ProcesarPendientesAsync(ahora.AddSeconds(10), default));
        Assert.Equal(EstadoComprobante.PENDIENTE, (await db.Comprobantes.FindAsync(compRecuperable.Id))!.Estado);
        Assert.Equal(EstadoComprobante.PENDIENTE, (await db.Comprobantes.FindAsync(compSiempreFalla.Id))!.Estado);

        // Intento 3: el recuperable pasa a GENERADO y el otro pasa a ERROR
        Assert.Equal(2, await servicio.ProcesarPendientesAsync(ahora.AddSeconds(15), default));
        var rec = (await db.Comprobantes.FindAsync(compRecuperable.Id))!;
        var err = (await db.Comprobantes.FindAsync(compSiempreFalla.Id))!;

        Assert.Equal(EstadoComprobante.GENERADO, rec.Estado);
        Assert.NotNull(rec.EmitidoEn);
        Assert.Equal($"/api/v1/comprobantes/{rec.Id}/pdf", rec.UrlPdf);

        Assert.Equal(EstadoComprobante.ERROR, err.Estado);
        Assert.Null(err.EmitidoEn);
        Assert.Null(err.UrlPdf);

        // Intento 4: ya no queda ningún PENDIENTE
        Assert.Equal(0, await servicio.ProcesarPendientesAsync(ahora.AddSeconds(20), default));
    }

    [Fact]
    public async Task Flujo_completo_evento_HTTP_crea_pendiente_worker_genera_y_cliente_descarga_PDF()
    {
        await using var api = new ApiDePrueba();
        var clienteId = Guid.NewGuid();
        var viajeId = Guid.NewGuid();
        var pagoId = Guid.NewGuid();

        using var servicio = api.ClienteServicio();
        using var cliente = api.CreateClient();
        cliente.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", ApiDePrueba.Token(["CLIENTE"], sub: clienteId.ToString()));

        var evento = new
        {
            eventoId = Guid.NewGuid(),
            tipo = "PAGO_CAPTURADO",
            origen = "M7",
            ocurridoEn = Eventos.Momento,
            viajeId,
            pagoId,
            destinatarios = new[]
            {
                new
                {
                    usuarioId = clienteId,
                    rol = "CLIENTE",
                    email = "pasajero@test.com",
                    canalesPreferidos = new[] { "EMAIL" }
                }
            },
            detalle = new
            {
                importe = new { monto = 7890.25m, moneda = "ARS" }
            }
        };

        // 1. Ingresa el evento por HTTP -> 202 Accepted
        using var rEvento = await servicio.SendAsync(Json.Post("/api/v1/eventos", evento));
        Assert.Equal(HttpStatusCode.Accepted, rEvento.StatusCode);

        // 2. El comprobante existe en PENDIENTE; el PDF todavía da 409
        using var rLista = await cliente.GetAsync($"/api/v1/comprobantes?viajeId={viajeId}");
        Assert.Equal(HttpStatusCode.OK, rLista.StatusCode);
        var item = (await rLista.LeerAsync()).GetProperty("items")[0];
        var comprobanteId = item.GetProperty("comprobanteId").GetGuid();
        Assert.Equal("PENDIENTE", item.GetProperty("estado").GetString());
        Assert.Equal("PAGO", item.GetProperty("motivo").GetString());
        Assert.False(item.TryGetProperty("urlPdf", out _));

        using var rPdfAntes = await cliente.GetAsync($"/api/v1/comprobantes/{comprobanteId}/pdf");
        Assert.Equal(HttpStatusCode.Conflict, rPdfAntes.StatusCode);

        // 3. El worker en segundo plano procesa el comprobante -> pasa a GENERADO
        Assert.Equal(1, await api.ProcesarComprobantesAsync(Eventos.Momento.AddSeconds(2)));

        using var rDetalle = await cliente.GetAsync($"/api/v1/comprobantes/{comprobanteId}");
        Assert.Equal(HttpStatusCode.OK, rDetalle.StatusCode);
        var detalle = await rDetalle.LeerAsync();
        Assert.Equal("GENERADO", detalle.GetProperty("estado").GetString());
        Assert.Equal($"/api/v1/comprobantes/{comprobanteId}/pdf", detalle.GetProperty("urlPdf").GetString());
        Assert.True(detalle.TryGetProperty("emitidoEn", out _));

        // 4. Descarga del PDF real generado con QuestPDF
        using var rPdf = await cliente.GetAsync($"/api/v1/comprobantes/{comprobanteId}/pdf");
        Assert.Equal(HttpStatusCode.OK, rPdf.StatusCode);
        Assert.Equal("application/pdf", rPdf.Content.Headers.ContentType?.MediaType);
        Assert.True(rPdf.Headers.CacheControl?.NoStore);
        var bytes = await rPdf.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytes, 0, 5));
    }

    private sealed class PdfProgramable(Func<Comprobante, byte[]> generar) : IComprobantePdfService
    {
        public byte[] Generar(Comprobante comprobante) => generar(comprobante);
    }
}
