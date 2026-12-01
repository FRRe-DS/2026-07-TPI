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

namespace M8.Notificaciones.Tests.Documentos;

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

    private static HttpClient ClienteDe(ApiDePrueba api, Guid sub)
    {
        var client = api.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiDePrueba.Token(["CLIENTE"], sub: sub.ToString()));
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
