using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using M8.Notificaciones.Api.Features.Documentos.Dtos;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using M8.Notificaciones.Tests.Observability;
using StackExchange.Redis;

namespace M8.Notificaciones.Tests.Documentos;

public sealed class QrTests
{
    [Fact]
    public async Task GenerarAsync_devuelve_base64_puro_de_png_valido()
    {
        var tran = MedicionesTests.RedisProxy.Crear<ITransaction>(metodo => metodo switch
        {
            "AddCondition" => null!,
            "StringSetAsync" => Task.FromResult(true),
            "ExecuteAsync" => Task.FromResult(true),
            _ => throw new NotSupportedException(metodo)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult(RedisValue.Null),
            "CreateTransaction" => tran,
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var respuesta = await servicio.GenerarAsync(Guid.NewGuid(), Guid.NewGuid(), 120);

        Assert.False(respuesta.ImagenPng.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        var png = Convert.FromBase64String(respuesta.ImagenPng);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
    }

    [Fact]
    public async Task GenerarAsync_lanza_conflicto_si_agota_reintentos_por_concurrencia()
    {
        var intentos = 0;
        var tran = MedicionesTests.RedisProxy.Crear<ITransaction>(metodo => metodo switch
        {
            "AddCondition" => null!,
            "StringSetAsync" => Task.FromResult(true),
            "ExecuteAsync" => Task.FromResult((++intentos) < 0),
            _ => throw new NotSupportedException(metodo)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult(RedisValue.Null),
            "CreateTransaction" => tran,
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        await Assert.ThrowsAsync<ConflictoConcurrenciaQrException>(() =>
            servicio.GenerarAsync(Guid.NewGuid(), Guid.NewGuid(), 120));
        Assert.Equal(5, intentos);
    }

    [Theory]
    [InlineData("Reemplazado", EstadoValidacionQr.Reemplazado)]
    [InlineData("Usado", EstadoValidacionQr.YaUsado)]
    public async Task ConsumirAsync_relee_redis_cuando_falla_transaccion_para_distinguir_usado_de_reemplazado(
        string estadoActualEnRedis, EstadoValidacionQr esperado)
    {
        var viajeId = Guid.NewGuid();
        var qrId = Guid.NewGuid();
        var expiraEn = DateTime.UtcNow.AddMinutes(5);
        var lecturas = 0;
        var jsonVigente = JsonSerializer.Serialize(new { QrId = qrId, ViajeId = viajeId, Estado = "Vigente", ExpiraEn = expiraEn });
        var jsonPosterior = JsonSerializer.Serialize(new { QrId = qrId, ViajeId = viajeId, Estado = estadoActualEnRedis, ExpiraEn = expiraEn });

        var tran = MedicionesTests.RedisProxy.Crear<ITransaction>(metodo => metodo switch
        {
            "AddCondition" => null!,
            "StringSetAsync" => Task.FromResult(true),
            "KeyDeleteAsync" => Task.FromResult(true),
            "ExecuteAsync" => Task.FromResult(false),
            _ => throw new NotSupportedException(metodo)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult((RedisValue)(++lecturas == 1 ? jsonVigente : jsonPosterior)),
            "CreateTransaction" => tran,
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await servicio.ConsumirAsync("token-de-prueba", viajeId);

        Assert.Equal(esperado, resultado.Estado);
        Assert.Equal(2, lecturas);
    }

    [Fact]
    public async Task GenerarQr_exige_roles_ownership_y_cabecera_no_store_con_idempotencia_por_sub()
    {
        var doble = new QrServiceEnMemoria();
        await using var baseApi = new ApiDePrueba();
        using var api = baseApi.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IQrService>();
            s.AddSingleton<IQrService>(doble);
        }));

        var viajeId = Guid.NewGuid();
        var clienteA = Guid.NewGuid();
        var clienteB = Guid.NewGuid();
        var ruta = $"/api/v1/viajes/{viajeId}/qr";

        // Sin token -> 401
        using var anonimo = api.CreateClient();
        using var r401 = await anonimo.SendAsync(Json.Post(ruta, new { clienteId = clienteA }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Unauthorized, r401.StatusCode);

        // OPERADOR -> 403
        using var operador = CrearCliente(api, ["OPERADOR"], clienteA);
        using var rOp = await operador.SendAsync(Json.Post(ruta, new { clienteId = clienteA }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, rOp.StatusCode);

        // CLIENTE pidiendo QR de otro cliente -> 403
        using var httpClienteA = CrearCliente(api, ["CLIENTE"], clienteA, azp: "app-movil");
        using var rAjeno = await httpClienteA.SendAsync(Json.Post(ruta, new { clienteId = clienteB }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, rAjeno.StatusCode);

        // CLIENTE pidiendo su propio QR -> 201 + Cache-Control: no-store + base64 puro
        var mismaClave = Guid.NewGuid().ToString();
        using var r201 = await httpClienteA.SendAsync(Json.Post(ruta, new { clienteId = clienteA }, mismaClave));
        Assert.Equal(HttpStatusCode.Created, r201.StatusCode);
        Assert.True(r201.Headers.CacheControl?.NoStore);
        var json1 = await r201.LeerAsync();
        Assert.False(json1.GetProperty("imagenPng").GetString()!.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, doble.LlamadasGenerar);

        // Replay idempotente -> mismo 201 + Cache-Control: no-store sin regenerar
        using var rReplay = await httpClienteA.SendAsync(Json.Post(ruta, new { clienteId = clienteA }, mismaClave));
        Assert.Equal(HttpStatusCode.Created, rReplay.StatusCode);
        Assert.True(rReplay.Headers.CacheControl?.NoStore);
        Assert.Equal(json1.GetProperty("qrId").GetGuid(), (await rReplay.LeerAsync()).GetProperty("qrId").GetGuid());
        Assert.Equal(1, doble.LlamadasGenerar);

        // Misma clave y distinto cuerpo -> 422
        using var r422 = await httpClienteA.SendAsync(Json.Post(ruta, new { clienteId = clienteA, validezSegundos = 120 }, mismaClave));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r422.StatusCode);
        Assert.Equal("/errores/idempotency-key-reutilizada", (await r422.LeerAsync()).GetProperty("type").GetString());

        // Otro CLIENTE con igual azp y misma Idempotency-Key -> NO colisiona (201 nuevo)
        using var httpClienteB = CrearCliente(api, ["CLIENTE"], clienteB, azp: "app-movil");
        using var rClienteB = await httpClienteB.SendAsync(Json.Post(ruta, new { clienteId = clienteB }, mismaClave));
        Assert.Equal(HttpStatusCode.Created, rClienteB.StatusCode);
        Assert.Equal(2, doble.LlamadasGenerar);

        // SERVICIO puede generar para cualquier clienteId -> 201
        using var servicio = CrearCliente(api, ["viajes-be"], Guid.NewGuid(), azp: "grupo-05");
        using var rServicio = await servicio.SendAsync(Json.Post(ruta, new { clienteId = clienteA, validezSegundos = 90 }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Created, rServicio.StatusCode);
        Assert.True(rServicio.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task GenerarQr_rechaza_entradas_invalidas_400_415_y_conflicto_concurrencia_409()
    {
        var doble = new QrServiceEnMemoria();
        await using var baseApi = new ApiDePrueba();
        using var api = baseApi.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IQrService>();
            s.AddSingleton<IQrService>(doble);
        }));

        var viajeId = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        using var servicio = CrearCliente(api, ["viajes-be"], Guid.NewGuid(), azp: "grupo-05");

        // Sin Idempotency-Key -> 400
        using var rSinClave = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }));
        Assert.Equal(HttpStatusCode.BadRequest, rSinClave.StatusCode);

        // viajeId Guid.Empty -> 400
        using var rViajeVacio = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{Guid.Empty}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rViajeVacio.StatusCode);

        // clienteId Guid.Empty -> 400
        using var rClienteVacio = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId = Guid.Empty }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rClienteVacio.StatusCode);

        // Falta clienteId -> 400 (JsonRequired)
        using var rSinCliente = await PostCrudoAsync(servicio, $"/api/v1/viajes/{viajeId}/qr", """{"validezSegundos":60}""", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, rSinCliente.StatusCode);

        // Propiedad desconocida (additionalProperties: false) -> 400
        using var rExtra = await PostCrudoAsync(servicio, $"/api/v1/viajes/{viajeId}/qr",
            $$"""{"clienteId":"{{clienteId}}","extra":true}""", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, rExtra.StatusCode);

        // Content-Type no JSON -> 415
        using var req415 = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/viajes/{viajeId}/qr")
        {
            Content = new StringContent("texto", Encoding.UTF8, "text/plain")
        };
        req415.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var r415 = await servicio.SendAsync(req415);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, r415.StatusCode);

        // Concurrencia agotada -> 409 application/problem+json
        doble.ForzarConflictoGenerar = true;
        using var r409 = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, r409.StatusCode);
        Assert.Equal("application/problem+json", r409.Content.Headers.ContentType?.MediaType);
        Assert.Equal("/errores/conflicto-de-concurrencia", (await r409.LeerAsync()).GetProperty("type").GetString());
    }

    [Fact]
    public async Task ValidarQr_cumple_seguridad_idempotencia_contrato_y_codigos_de_error()
    {
        var doble = new QrServiceEnMemoria();
        await using var baseApi = new ApiDePrueba();
        using var api = baseApi.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IQrService>();
            s.AddSingleton<IQrService>(doble);
        }));

        var viajeId = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        using var servicio = CrearCliente(api, ["viajes-be"], Guid.NewGuid(), azp: "grupo-05");
        using var cliente = CrearCliente(api, ["CLIENTE"], clienteId);

        // CLIENTE -> 403
        using var r403 = await cliente.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, r403.StatusCode);

        // Sin Idempotency-Key -> 400
        using var rSinClave = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId }));
        Assert.Equal(HttpStatusCode.BadRequest, rSinClave.StatusCode);

        // Propiedad desconocida -> 400
        using var rExtra = await PostCrudoAsync(servicio, "/api/v1/qr/validaciones",
            $$"""{"token":"abc","viajeId":"{{viajeId}}","otro":1}""", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, rExtra.StatusCode);

        // Falta viajeId -> 400 (JsonRequired)
        using var rSinViaje = await PostCrudoAsync(servicio, "/api/v1/qr/validaciones",
            """{"token":"abc"}""", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, rSinViaje.StatusCode);

        // Content-Type no JSON -> 415
        using var req415 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qr/validaciones")
        {
            Content = new StringContent("texto", Encoding.UTF8, "text/plain")
        };
        req415.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var r415 = await servicio.SendAsync(req415);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, r415.StatusCode);

        // Generar QR y validarlo con Idempotency-Key
        using var rGen = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        var token = (await rGen.LeerAsync()).GetProperty("token").GetString()!;

        var claveVal = Guid.NewGuid().ToString();
        using var r200 = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token, viajeId }, claveVal));
        Assert.Equal(HttpStatusCode.OK, r200.StatusCode);

        // Reintento con misma Idempotency-Key -> mismo 200 (idempotente)
        using var rReplay = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token, viajeId }, claveVal));
        Assert.Equal(HttpStatusCode.OK, rReplay.StatusCode);

        // Segunda validación con otra Idempotency-Key -> 409 /errores/qr-usado
        using var rUsado = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token, viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, rUsado.StatusCode);
        Assert.Equal("application/problem+json", rUsado.Content.Headers.ContentType?.MediaType);
        Assert.Equal("/errores/qr-usado", (await rUsado.LeerAsync()).GetProperty("type").GetString());

        // Token inexistente -> 404
        using var r404 = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "no-existe", viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.NotFound, r404.StatusCode);
        Assert.Equal("application/problem+json", r404.Content.Headers.ContentType?.MediaType);
    }

    private static HttpClient CrearCliente(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> api,
        string[] roles, Guid sub, string azp = "grupo-de-prueba")
    {
        var http = api.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            ApiDePrueba.Token(roles, sub: sub.ToString(), azp: azp));
        return http;
    }

    private static Task<HttpResponseMessage> PostCrudoAsync(HttpClient http, string ruta, string json, string clave)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, ruta)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("Idempotency-Key", clave);
        return http.SendAsync(req);
    }

    private sealed class QrServiceEnMemoria : IQrService
    {
        private readonly Dictionary<string, (Guid QrId, Guid ViajeId, bool Usado)> _tokens = new();
        public int LlamadasGenerar { get; private set; }
        public bool ForzarConflictoGenerar { get; set; }

        public Task<QrResponse> GenerarAsync(Guid viajeId, Guid clienteId, int validezSegundos)
        {
            LlamadasGenerar++;
            if (ForzarConflictoGenerar)
                throw new ConflictoConcurrenciaQrException("Conflicto simulado");

            var qrId = Guid.NewGuid();
            var token = "tok-" + Guid.NewGuid().ToString("N");
            _tokens[token] = (qrId, viajeId, false);
            return Task.FromResult(new QrResponse(
                QrId: qrId,
                ViajeId: viajeId,
                Estado: "VIGENTE",
                Token: token,
                ImagenPng: Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
                ExpiraEn: DateTime.UtcNow.AddSeconds(validezSegundos)));
        }

        public Task<ResultadoValidacionQr> ConsumirAsync(string token, Guid viajeId)
        {
            if (!_tokens.TryGetValue(token, out var reg))
                return Task.FromResult(new ResultadoValidacionQr(EstadoValidacionQr.NoExiste));
            if (reg.ViajeId != viajeId)
                return Task.FromResult(new ResultadoValidacionQr(EstadoValidacionQr.ViajeNoCoincide));
            if (reg.Usado)
                return Task.FromResult(new ResultadoValidacionQr(EstadoValidacionQr.YaUsado));

            _tokens[token] = reg with { Usado = true };
            return Task.FromResult(new ResultadoValidacionQr(
                EstadoValidacionQr.Exito,
                new ValidacionQr(reg.QrId, reg.ViajeId, DateTime.UtcNow)));
        }
    }
}
