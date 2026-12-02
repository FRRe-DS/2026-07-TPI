using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;
using M8.Notificaciones.Api.Features.Notificaciones.Entities;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using M8.Notificaciones.Tests.Observability;

namespace M8.Notificaciones.Tests.Documentos;

[Collection(nameof(MedicionesTests))]
public sealed class ReenvioComprobanteTests
{
    [Fact]
    public async Task Reenvio_crea_notificacion_privada_y_es_idempotente()
    {
        using var api = new ApiDePrueba();
        var clienteId = Guid.NewGuid();
        var comprobanteId = Guid.NewGuid();
        const string email = "privado@example.test";
        await SembrarAsync(api, new Comprobante
        {
            Id = comprobanteId,
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = clienteId,
            Motivo = MotivoComprobante.PAGO,
            Estado = EstadoComprobante.GENERADO,
            CreadoEn = DateTimeOffset.UtcNow,
            EmitidoEn = DateTimeOffset.UtcNow
        }, new ContactoDestinatario
        {
            UsuarioId = clienteId,
            Email = email,
            ActualizadoEn = DateTimeOffset.UtcNow
        });

        var http = ClienteDe(api, clienteId);
        const string clave = "reenvio-1";
        var ruta = $"/api/v1/comprobantes/{comprobanteId}/reenvios";
        var respuesta = await http.SendAsync(Json.Post(ruta, new { canal = "EMAIL" }, clave));

        Assert.Equal(HttpStatusCode.Accepted, respuesta.StatusCode);
        var json = await respuesta.Content.ReadAsStringAsync();
        Assert.DoesNotContain(email, json, StringComparison.Ordinal);
        using var documento = JsonDocument.Parse(json);
        var notificacionId = documento.RootElement.GetProperty("notificacionId").GetGuid();
        Assert.Equal(clienteId, documento.RootElement.GetProperty("destinatarioId").GetGuid());
        Assert.Equal("EMAIL", documento.RootElement.GetProperty("canal").GetString());
        Assert.Equal("PENDIENTE", documento.RootElement.GetProperty("estado").GetString());
        Assert.Equal($"/api/v1/notificaciones/{notificacionId}", respuesta.Headers.Location?.OriginalString);

        var repetida = await http.SendAsync(Json.Post(ruta, new { canal = "EMAIL" }, clave));
        Assert.Equal(HttpStatusCode.Accepted, repetida.StatusCode);
        using var jsonRepetido = JsonDocument.Parse(await repetida.Content.ReadAsStringAsync());
        Assert.Equal(notificacionId, jsonRepetido.RootElement.GetProperty("notificacionId").GetGuid());

        var guardada = await api.EnScopeAsync(async sp =>
            await sp.GetRequiredService<M8DbContext>().Notificaciones.SingleAsync());
        Assert.Equal(OrigenNotificacion.REENVIO, guardada.Origen);
        Assert.Equal(email, guardada.Contacto);
        Assert.Contains($"/api/v1/comprobantes/{comprobanteId}/pdf", guardada.Mensaje, StringComparison.Ordinal);
        Assert.DoesNotContain(email, guardada.Mensaje, StringComparison.Ordinal);

        // Despacho asíncrono completo: el proveedor recibe el correo al contacto registrado.
        Assert.Equal(1, await api.DespacharAsync());
        var enviado = Assert.Single(api.Proveedor.Enviados);
        Assert.Equal(email, enviado.Contacto);
        Assert.Contains($"/api/v1/comprobantes/{comprobanteId}/pdf", enviado.Mensaje, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reenvio_cubre_roles_401_403_415_422_uuid_invalido_operador_y_aislamiento_azp()
    {
        using var api = new ApiDePrueba();
        var clienteA = Guid.NewGuid();
        var clienteB = Guid.NewGuid();
        var compA = Guid.NewGuid();
        var compB = Guid.NewGuid();
        var compError = Guid.NewGuid();

        await api.EnScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<M8DbContext>();
            db.Comprobantes.AddRange(
                new Comprobante
                {
                    Id = compA,
                    EventoId = Guid.NewGuid(),
                    ViajeId = Guid.NewGuid(),
                    ClienteId = clienteA,
                    Motivo = MotivoComprobante.PAGO,
                    Estado = EstadoComprobante.GENERADO,
                    CreadoEn = DateTimeOffset.UtcNow,
                    EmitidoEn = DateTimeOffset.UtcNow
                },
                new Comprobante
                {
                    Id = compB,
                    EventoId = Guid.NewGuid(),
                    ViajeId = Guid.NewGuid(),
                    ClienteId = clienteB,
                    Motivo = MotivoComprobante.PAGO,
                    Estado = EstadoComprobante.GENERADO,
                    CreadoEn = DateTimeOffset.UtcNow,
                    EmitidoEn = DateTimeOffset.UtcNow
                },
                new Comprobante
                {
                    Id = compError,
                    EventoId = Guid.NewGuid(),
                    ViajeId = Guid.NewGuid(),
                    ClienteId = clienteA,
                    Motivo = MotivoComprobante.REINTEGRO,
                    Estado = EstadoComprobante.ERROR,
                    CreadoEn = DateTimeOffset.UtcNow
                });
            db.ContactosDestinatarios.AddRange(
                new ContactoDestinatario { UsuarioId = clienteA, Email = "a@example.test", ActualizadoEn = DateTimeOffset.UtcNow },
                new ContactoDestinatario { UsuarioId = clienteB, Email = "b@example.test", ActualizadoEn = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return true;
        });

        var anonimo = api.CreateClient();
        var servicio = api.ClienteServicio();
        var operador = api.ClienteOperador();
        var httpA = ClienteDe(api, clienteA, azp: "app-movil");
        var httpB = ClienteDe(api, clienteB, azp: "app-movil");

        // 401 sin token y 403 para rol SERVICIO
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonimo.SendAsync(Json.Post($"/api/v1/comprobantes/{compA}/reenvios", new { canal = "EMAIL" }, "k-401"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await servicio.SendAsync(Json.Post($"/api/v1/comprobantes/{compA}/reenvios", new { canal = "EMAIL" }, "k-403"))).StatusCode);

        // UUID inválido en ruta -> 400 problem+json
        var rUuid = await httpA.SendAsync(Json.Post("/api/v1/comprobantes/no-es-uuid/reenvios", new { canal = "EMAIL" }, "k-uuid"));
        Assert.Equal(HttpStatusCode.BadRequest, rUuid.StatusCode);
        Assert.Equal("application/problem+json", rUuid.Content.Headers.ContentType?.MediaType);

        // Content-Type no JSON -> 415
        using var req415 = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/comprobantes/{compA}/reenvios")
        {
            Content = new StringContent("canal=EMAIL", Encoding.UTF8, "text/plain")
        };
        req415.Headers.Add("Idempotency-Key", "k-415");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await httpA.SendAsync(req415)).StatusCode);

        // Estado ERROR -> 409 /errores/comprobante-no-generado
        var rErr = await httpA.SendAsync(Json.Post($"/api/v1/comprobantes/{compError}/reenvios", new { canal = "EMAIL" }, "k-err"));
        Assert.Equal(HttpStatusCode.Conflict, rErr.StatusCode);
        Assert.Equal("/errores/comprobante-no-generado", (await rErr.LeerAsync()).GetProperty("type").GetString());

        // Dos clientes con igual azp ("app-movil") y misma Idempotency-Key NO colisionan
        const string claveCompartida = "k-misma-clave";
        var rA = await httpA.SendAsync(Json.Post($"/api/v1/comprobantes/{compA}/reenvios", new { canal = "EMAIL" }, claveCompartida));
        Assert.Equal(HttpStatusCode.Accepted, rA.StatusCode);

        var rB = await httpB.SendAsync(Json.Post($"/api/v1/comprobantes/{compB}/reenvios", new { canal = "EMAIL" }, claveCompartida));
        Assert.Equal(HttpStatusCode.Accepted, rB.StatusCode);

        // Misma clave y distinto canal -> 422 /errores/idempotency-key-reutilizada
        var r422 = await httpA.SendAsync(Json.Post($"/api/v1/comprobantes/{compA}/reenvios", new { canal = "SMS" }, claveCompartida));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r422.StatusCode);
        Assert.Equal("/errores/idempotency-key-reutilizada", (await r422.LeerAsync()).GetProperty("type").GetString());

        // OPERADOR puede reenviar el comprobante de un cliente -> 202
        var rOp = await operador.SendAsync(Json.Post($"/api/v1/comprobantes/{compA}/reenvios", new { canal = "EMAIL" }, "k-op"));
        Assert.Equal(HttpStatusCode.Accepted, rOp.StatusCode);
    }

    [Fact]
    public async Task Reenvio_valida_propiedad_estado_canal_y_campos_desconocidos()
    {
        using var api = new ApiDePrueba();
        var clienteId = Guid.NewGuid();
        var otroClienteId = Guid.NewGuid();
        var generadoId = Guid.NewGuid();
        var pendienteId = Guid.NewGuid();
        await SembrarAsync(api,
            new Comprobante
            {
                Id = generadoId,
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteId,
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.GENERADO
            },
            new Comprobante
            {
                Id = pendienteId,
                EventoId = Guid.NewGuid(),
                ViajeId = Guid.NewGuid(),
                ClienteId = clienteId,
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.PENDIENTE
            });

        var cliente = ClienteDe(api, clienteId);
        var ajeno = ClienteDe(api, otroClienteId);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await cliente.SendAsync(Json.Post($"/api/v1/comprobantes/{Guid.Empty}/reenvios", new { canal = "EMAIL" }, "empty"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await cliente.SendAsync(Json.Post($"/api/v1/comprobantes/{generadoId}/reenvios", new { canal = "EMAIL" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await cliente.SendAsync(Json.Post($"/api/v1/comprobantes/{generadoId}/reenvios", new { canal = "FAX" }, "canal"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ajeno.SendAsync(Json.Post($"/api/v1/comprobantes/{generadoId}/reenvios", new { canal = "EMAIL" }, "owner"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await cliente.SendAsync(Json.Post($"/api/v1/comprobantes/{Guid.NewGuid()}/reenvios", new { canal = "EMAIL" }, "missing"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await cliente.SendAsync(Json.Post($"/api/v1/comprobantes/{pendienteId}/reenvios", new { canal = "EMAIL" }, "state"))).StatusCode);

        using var solicitudExtra = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/comprobantes/{generadoId}/reenvios")
        {
            Content = new StringContent(
                """{"canal":"EMAIL","emailDestino":"externo@example.test"}""",
                Encoding.UTF8,
                "application/json")
        };
        solicitudExtra.Headers.Add("Idempotency-Key", "extra");
        var extra = await cliente.SendAsync(solicitudExtra);
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);

        var notificaciones = await api.EnScopeAsync(async sp =>
            await sp.GetRequiredService<M8DbContext>().Notificaciones.CountAsync());
        Assert.Equal(0, notificaciones);
    }

    private static HttpClient ClienteDe(ApiDePrueba api, Guid sub, string azp = "grupo-de-prueba")
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiDePrueba.Token(["CLIENTE"], sub: sub.ToString(), azp: azp));
        return client;
    }

    private static async Task SembrarAsync(ApiDePrueba api, Comprobante comprobante, ContactoDestinatario? contacto = null)
    {
        await api.EnScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<M8DbContext>();
            db.Comprobantes.Add(comprobante);
            if (contacto is not null)
                db.ContactosDestinatarios.Add(contacto);
            await db.SaveChangesAsync();
            return true;
        });
    }

    private static async Task SembrarAsync(ApiDePrueba api, params Comprobante[] comprobantes)
    {
        await api.EnScopeAsync(async sp =>
        {
            sp.GetRequiredService<M8DbContext>().Comprobantes.AddRange(comprobantes);
            await sp.GetRequiredService<M8DbContext>().SaveChangesAsync();
            return true;
        });
    }
}
