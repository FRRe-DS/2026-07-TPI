using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using QuestPDF.Infrastructure;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using M8.Notificaciones.Tests.Observability;

namespace M8.Notificaciones.Tests.Documentos;

[Collection(nameof(MedicionesTests))]
public sealed class ComprobantesLecturaTests
{
    static ComprobantesLecturaTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    [Fact]
    public void Modelo_Comprobantes_coincide_con_el_snapshot_sin_cambios_pendientes()
    {
        var opciones = new DbContextOptionsBuilder<M8DbContext>()
            .UseNpgsql("Host=localhost;Database=m8_check;Username=test;Password=test")
            .Options;

        using var db = new M8DbContext(opciones);
        var assembly = db.GetService<IMigrationsAssembly>();
        var differ = db.GetService<IMigrationsModelDiffer>();
        var modelRuntimeInitializer = db.GetService<IModelRuntimeInitializer>();

        var snapshotModel = assembly.ModelSnapshot is not null
            ? modelRuntimeInitializer.Initialize(assembly.ModelSnapshot.Model).GetRelationalModel()
            : null;
        var currentModel = db.GetService<IDesignTimeModel>().Model.GetRelationalModel();

        var diferencias = differ.GetDifferences(snapshotModel, currentModel);
        Assert.Empty(diferencias);
    }

    [Fact]
    public void ComprobantePdfService_genera_pdf_valido_con_y_sin_importe()
    {
        var servicio = new ComprobantePdfService();
        var conImporte = new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            PagoId = Guid.NewGuid(),
            Motivo = MotivoComprobante.PAGO,
            Estado = EstadoComprobante.GENERADO,
            MontoTotal = 12345.67m,
            Moneda = "ARS",
            CreadoEn = DateTimeOffset.UtcNow,
            EmitidoEn = DateTimeOffset.UtcNow
        };
        var sinImporte = new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            Motivo = MotivoComprobante.FINALIZACION_VIAJE,
            Estado = EstadoComprobante.GENERADO,
            MontoTotal = null,
            Moneda = null,
            CreadoEn = DateTimeOffset.UtcNow,
            EmitidoEn = DateTimeOffset.UtcNow
        };

        var bytesConImporte = servicio.Generar(conImporte);
        var bytesSinImporte = servicio.Generar(sinImporte);

        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytesConImporte, 0, 5));
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(bytesSinImporte, 0, 5));
    }

    [Fact]
    public async Task Listar_comprobantes_aisla_por_cliente_y_rechaza_filtro_clienteId_de_CLIENTE()
    {
        using var api = new ApiDePrueba();
        var clienteA = Guid.NewGuid();
        var clienteB = Guid.NewGuid();
        var baseFecha = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        await SembrarAsync(api,
            new Comprobante
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000002"),
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteA,
                Motivo = MotivoComprobante.FINALIZACION_VIAJE,
                Estado = EstadoComprobante.PENDIENTE,
                CreadoEn = baseFecha
            },
            new Comprobante
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteA,
                PagoId = Guid.NewGuid(),
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.GENERADO,
                MontoTotal = 3500.50m,
                Moneda = "ARS",
                CreadoEn = baseFecha,
                EmitidoEn = baseFecha.AddSeconds(5),
                UrlPdf = "/api/v1/comprobantes/00000000-0000-0000-0000-000000000001/pdf"
            },
            new Comprobante
            {
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteB,
                Motivo = MotivoComprobante.REINTEGRO,
                Estado = EstadoComprobante.GENERADO,
                MontoTotal = 1000m,
                Moneda = "ARS",
                CreadoEn = baseFecha.AddMinutes(1),
                EmitidoEn = baseFecha.AddMinutes(1),
                UrlPdf = "/api/v1/comprobantes/otro/pdf"
            });

        // Sin token -> 401
        var sinToken = await api.CreateClient().GetAsync("/api/v1/comprobantes");
        Assert.Equal(HttpStatusCode.Unauthorized, sinToken.StatusCode);

        // SERVICIO -> 403
        var servicioProhibido = await api.ClienteServicio().GetAsync("/api/v1/comprobantes");
        Assert.Equal(HttpStatusCode.Forbidden, servicioProhibido.StatusCode);

        // CLIENTE pasando clienteId -> 403
        var httpClienteA = ClienteDe(api, clienteA, "CLIENTE");
        var prohibido = await httpClienteA.GetAsync($"/api/v1/comprobantes?clienteId={clienteA}");
        Assert.Equal(HttpStatusCode.Forbidden, prohibido.StatusCode);

        // CLIENTE sin clienteId ve solo los suyos, orden determinista (CreadoEn desc, Id asc) y nulos omitidos
        var respCliente = await httpClienteA.GetAsync("/api/v1/comprobantes?page=0&size=20");
        Assert.Equal(HttpStatusCode.OK, respCliente.StatusCode);

        using var doc = JsonDocument.Parse(await respCliente.Content.ReadAsStringAsync());
        Assert.Equal(0, doc.RootElement.GetProperty("page").GetInt32());
        Assert.Equal(20, doc.RootElement.GetProperty("size").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("totalElementos").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("totalPaginas").GetInt32());

        var items = doc.RootElement.GetProperty("items");
        Assert.Equal("00000000-0000-0000-0000-000000000001", items[0].GetProperty("comprobanteId").GetString());
        Assert.Equal("PAGO", items[0].GetProperty("motivo").GetString());
        Assert.Equal("GENERADO", items[0].GetProperty("estado").GetString());
        Assert.True(items[0].TryGetProperty("importe", out _));
        Assert.True(items[0].TryGetProperty("urlPdf", out _));

        // El PENDIENTE omite pagoId, importe, emitidoEn y urlPdf
        Assert.Equal("00000000-0000-0000-0000-000000000002", items[1].GetProperty("comprobanteId").GetString());
        Assert.Equal("PENDIENTE", items[1].GetProperty("estado").GetString());
        Assert.False(items[1].TryGetProperty("pagoId", out _));
        Assert.False(items[1].TryGetProperty("importe", out _));
        Assert.False(items[1].TryGetProperty("emitidoEn", out _));
        Assert.False(items[1].TryGetProperty("urlPdf", out _));

        // OPERADOR puede filtrar por clienteB
        var httpOperador = api.ClienteCon("OPERADOR");
        var respOperador = await httpOperador.GetAsync($"/api/v1/comprobantes?clienteId={clienteB}");
        Assert.Equal(HttpStatusCode.OK, respOperador.StatusCode);
        using var docOp = JsonDocument.Parse(await respOperador.Content.ReadAsStringAsync());
        Assert.Equal(1, docOp.RootElement.GetProperty("totalElementos").GetInt32());

        // Paginación inválida -> 400 problem+json
        var malaPagina = await httpOperador.GetAsync("/api/v1/comprobantes?page=-1&size=0");
        Assert.Equal(HttpStatusCode.BadRequest, malaPagina.StatusCode);
        Assert.Equal("application/problem+json", malaPagina.Content.Headers.ContentType?.MediaType);

        var tamanoExcedido = await httpOperador.GetAsync("/api/v1/comprobantes?page=0&size=101");
        Assert.Equal(HttpStatusCode.BadRequest, tamanoExcedido.StatusCode);
        Assert.Equal("application/problem+json", tamanoExcedido.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Obtener_y_descargar_pdf_cumplen_contrato_rutas_ownership_y_cache_control()
    {
        using var api = new ApiDePrueba();
        var clienteA = Guid.NewGuid();
        var clienteB = Guid.NewGuid();
        var generadoId = Guid.NewGuid();
        var pendienteId = Guid.NewGuid();
        var errorId = Guid.NewGuid();

        await SembrarAsync(api,
            new Comprobante
            {
                Id = generadoId,
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteA,
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.GENERADO,
                MontoTotal = 4200m,
                Moneda = "ARS",
                CreadoEn = DateTimeOffset.UtcNow,
                EmitidoEn = DateTimeOffset.UtcNow,
                UrlPdf = $"/api/v1/comprobantes/{generadoId}/pdf"
            },
            new Comprobante
            {
                Id = pendienteId,
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteA,
                Motivo = MotivoComprobante.FINALIZACION_VIAJE,
                Estado = EstadoComprobante.PENDIENTE,
                CreadoEn = DateTimeOffset.UtcNow
            },
            new Comprobante
            {
                Id = errorId,
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteA,
                Motivo = MotivoComprobante.REINTEGRO,
                Estado = EstadoComprobante.ERROR,
                CreadoEn = DateTimeOffset.UtcNow
            });

        var anonimo = api.CreateClient();
        var httpServicio = api.ClienteServicio();
        var httpA = ClienteDe(api, clienteA, "CLIENTE");
        var httpB = ClienteDe(api, clienteB, "CLIENTE");
        var httpOp = api.ClienteCon("OPERADOR");

        // Sin token -> 401 en detalle y PDF
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonimo.GetAsync($"/api/v1/comprobantes/{generadoId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonimo.GetAsync($"/api/v1/comprobantes/{generadoId}/pdf")).StatusCode);

        // SERVICIO -> 403 en detalle y PDF
        Assert.Equal(HttpStatusCode.Forbidden, (await httpServicio.GetAsync($"/api/v1/comprobantes/{generadoId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await httpServicio.GetAsync($"/api/v1/comprobantes/{generadoId}/pdf")).StatusCode);

        // UUID inválido (sin :guid en la ruta) -> 400 problem+json (NO 404)
        var uuidInvalidoDetalle = await httpA.GetAsync("/api/v1/comprobantes/no-es-uuid");
        Assert.Equal(HttpStatusCode.BadRequest, uuidInvalidoDetalle.StatusCode);
        Assert.Equal("application/problem+json", uuidInvalidoDetalle.Content.Headers.ContentType?.MediaType);

        var uuidInvalidoPdf = await httpA.GetAsync("/api/v1/comprobantes/no-es-uuid/pdf");
        Assert.Equal(HttpStatusCode.BadRequest, uuidInvalidoPdf.StatusCode);
        Assert.Equal("application/problem+json", uuidInvalidoPdf.Content.Headers.ContentType?.MediaType);

        // No existe -> 404 problem+json en detalle y PDF
        var noExiste = await httpA.GetAsync($"/api/v1/comprobantes/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, noExiste.StatusCode);
        Assert.Equal("application/problem+json", noExiste.Content.Headers.ContentType?.MediaType);

        var noExistePdf = await httpA.GetAsync($"/api/v1/comprobantes/{Guid.NewGuid()}/pdf");
        Assert.Equal(HttpStatusCode.NotFound, noExistePdf.StatusCode);
        Assert.Equal("application/problem+json", noExistePdf.Content.Headers.ContentType?.MediaType);

        // CLIENTE ajeno -> 403 en detalle y PDF
        Assert.Equal(HttpStatusCode.Forbidden, (await httpB.GetAsync($"/api/v1/comprobantes/{generadoId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await httpB.GetAsync($"/api/v1/comprobantes/{generadoId}/pdf")).StatusCode);

        // PDF de comprobante PENDIENTE o ERROR -> 409 /errores/comprobante-no-generado en problem+json
        var conflicto = await httpA.GetAsync($"/api/v1/comprobantes/{pendienteId}/pdf");
        Assert.Equal(HttpStatusCode.Conflict, conflicto.StatusCode);
        Assert.Equal("application/problem+json", conflicto.Content.Headers.ContentType?.MediaType);
        using (var docConf = JsonDocument.Parse(await conflicto.Content.ReadAsStringAsync()))
        {
            Assert.Equal("/errores/comprobante-no-generado", docConf.RootElement.GetProperty("type").GetString());
        }

        var conflictoError = await httpA.GetAsync($"/api/v1/comprobantes/{errorId}/pdf");
        Assert.Equal(HttpStatusCode.Conflict, conflictoError.StatusCode);
        using (var docErr = JsonDocument.Parse(await conflictoError.Content.ReadAsStringAsync()))
        {
            Assert.Equal("/errores/comprobante-no-generado", docErr.RootElement.GetProperty("type").GetString());
        }

        // PDF de comprobante GENERADO -> 200 application/pdf + %PDF- + Cache-Control: no-store
        var pdfResp = await httpA.GetAsync($"/api/v1/comprobantes/{generadoId}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);
        Assert.Equal("application/pdf", pdfResp.Content.Headers.ContentType?.MediaType);
        Assert.True(pdfResp.Headers.CacheControl?.NoStore);
        var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        // OPERADOR puede consultar y descargar el comprobante de clienteA
        Assert.Equal(HttpStatusCode.OK, (await httpOp.GetAsync($"/api/v1/comprobantes/{generadoId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await httpOp.GetAsync($"/api/v1/comprobantes/{generadoId}/pdf")).StatusCode);
    }

    private static HttpClient ClienteDe(ApiDePrueba api, Guid sub, params string[] roles)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiDePrueba.Token(roles, sub: sub.ToString()));
        return client;
    }

    private static async Task SembrarAsync(ApiDePrueba api, params Comprobante[] comprobantes)
    {
        using var scope = api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<M8DbContext>();
        db.Comprobantes.AddRange(comprobantes);
        await db.SaveChangesAsync();
    }
}
