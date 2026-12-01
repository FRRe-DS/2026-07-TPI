using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using M8.Notificaciones.Api.Features.Documentos.Dtos;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using M8.Notificaciones.Tests.Observability;
using StackExchange.Redis;

namespace M8.Notificaciones.Tests.Documentos;

[Collection(nameof(MedicionesTests))]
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

    [Fact]
    public async Task ConsumirAsync_devuelve_exito_y_datos_cuando_transaccion_confirma()
    {
        var viajeId = Guid.NewGuid();
        var qrId = Guid.NewGuid();
        var jsonVigente = JsonSerializer.Serialize(new
        {
            QrId = qrId,
            ViajeId = viajeId,
            Estado = "Vigente",
            ExpiraEn = DateTime.UtcNow.AddMinutes(5)
        });

        var tran = MedicionesTests.RedisProxy.Crear<ITransaction>(metodo => metodo switch
        {
            "AddCondition" => null!,
            "StringSetAsync" => Task.FromResult(true),
            "KeyDeleteAsync" => Task.FromResult(true),
            "ExecuteAsync" => Task.FromResult(true),
            _ => throw new NotSupportedException(metodo)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult((RedisValue)jsonVigente),
            "CreateTransaction" => tran,
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await servicio.ConsumirAsync("token-valido", viajeId);

        Assert.Equal(EstadoValidacionQr.Exito, resultado.Estado);
        Assert.NotNull(resultado.Datos);
        Assert.Equal(qrId, resultado.Datos!.QrId);
        Assert.Equal(viajeId, resultado.Datos.ViajeId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{json-invalido")]
    public async Task ConsumirAsync_devuelve_no_existe_si_clave_falta_o_json_es_corrupto(string? valorEnRedis)
    {
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult(valorEnRedis is null ? RedisValue.Null : (RedisValue)valorEnRedis),
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await servicio.ConsumirAsync("token-cualquiera", Guid.NewGuid());

        Assert.Equal(EstadoValidacionQr.NoExiste, resultado.Estado);
        Assert.Null(resultado.Datos);
    }

    [Fact]
    public async Task ConsumirAsync_devuelve_expirado_cuando_vencio_la_validez()
    {
        var viajeId = Guid.NewGuid();
        var jsonExpirado = JsonSerializer.Serialize(new
        {
            QrId = Guid.NewGuid(),
            ViajeId = viajeId,
            Estado = "Vigente",
            ExpiraEn = DateTime.UtcNow.AddSeconds(-5)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult((RedisValue)jsonExpirado),
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await servicio.ConsumirAsync("token-expirado", viajeId);

        Assert.Equal(EstadoValidacionQr.Expirado, resultado.Estado);
        Assert.Null(resultado.Datos);
    }

    [Theory]
    [InlineData("Vigente")]
    [InlineData("Usado")]
    [InlineData("Reemplazado")]
    public async Task ConsumirAsync_devuelve_viaje_no_coincide_antes_de_revelar_estado(string estadoEnRedis)
    {
        var viajeDelQr = Guid.NewGuid();
        var otroViaje = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new
        {
            QrId = Guid.NewGuid(),
            ViajeId = viajeDelQr,
            Estado = estadoEnRedis,
            ExpiraEn = DateTime.UtcNow.AddMinutes(5)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult((RedisValue)json),
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await servicio.ConsumirAsync("token-ajeno", otroViaje);

        Assert.Equal(EstadoValidacionQr.ViajeNoCoincide, resultado.Estado);
    }

    [Theory]
    [InlineData("Usado", EstadoValidacionQr.YaUsado)]
    [InlineData("Reemplazado", EstadoValidacionQr.Reemplazado)]
    public async Task ConsumirAsync_devuelve_usado_o_reemplazado_segun_estado_previo_en_redis(
        string estadoEnRedis, EstadoValidacionQr esperado)
    {
        var viajeId = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new
        {
            QrId = Guid.NewGuid(),
            ViajeId = viajeId,
            Estado = estadoEnRedis,
            ExpiraEn = DateTime.UtcNow.AddMinutes(5)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(metodo => metodo switch
        {
            "StringGetAsync" => Task.FromResult((RedisValue)json),
            _ => throw new NotSupportedException(metodo)
        });
        var servicio = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await servicio.ConsumirAsync("token-estado", viajeId);

        Assert.Equal(esperado, resultado.Estado);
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
        await using var api = new ApiDePrueba();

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
        Assert.Equal(1, api.Qr.LlamadasGenerar);

        // Replay idempotente -> mismo 201 + Cache-Control: no-store sin regenerar
        using var rReplay = await httpClienteA.SendAsync(Json.Post(ruta, new { clienteId = clienteA }, mismaClave));
        Assert.Equal(HttpStatusCode.Created, rReplay.StatusCode);
        Assert.True(rReplay.Headers.CacheControl?.NoStore);
        Assert.Equal(json1.GetProperty("qrId").GetGuid(), (await rReplay.LeerAsync()).GetProperty("qrId").GetGuid());
        Assert.Equal(1, api.Qr.LlamadasGenerar);

        // Misma clave y distinto cuerpo -> 422
        using var r422 = await httpClienteA.SendAsync(Json.Post(ruta, new { clienteId = clienteA, validezSegundos = 120 }, mismaClave));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r422.StatusCode);
        Assert.Equal("/errores/idempotency-key-reutilizada", (await r422.LeerAsync()).GetProperty("type").GetString());

        // Otro CLIENTE con igual azp y misma Idempotency-Key -> NO colisiona (201 nuevo)
        using var httpClienteB = CrearCliente(api, ["CLIENTE"], clienteB, azp: "app-movil");
        using var rClienteB = await httpClienteB.SendAsync(Json.Post(ruta, new { clienteId = clienteB }, mismaClave));
        Assert.Equal(HttpStatusCode.Created, rClienteB.StatusCode);
        Assert.Equal(2, api.Qr.LlamadasGenerar);

        // SERVICIO puede generar para cualquier clienteId -> 201
        using var servicio = CrearCliente(api, ["viajes-be"], Guid.NewGuid(), azp: "grupo-05");
        using var rServicio = await servicio.SendAsync(Json.Post(ruta, new { clienteId = clienteA, validezSegundos = 90 }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Created, rServicio.StatusCode);
        Assert.True(rServicio.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task GenerarQr_rechaza_entradas_invalidas_400_415_y_conflicto_concurrencia_409()
    {
        await using var api = new ApiDePrueba();

        var viajeId = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        using var servicio = CrearCliente(api, ["viajes-be"], Guid.NewGuid(), azp: "grupo-05");

        // Sin Idempotency-Key -> 400
        using var rSinClave = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }));
        Assert.Equal(HttpStatusCode.BadRequest, rSinClave.StatusCode);

        // UUID inválido en ruta -> 400 problem+json
        using var rUuidInvalido = await servicio.SendAsync(Json.Post("/api/v1/viajes/no-es-uuid/qr", new { clienteId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rUuidInvalido.StatusCode);
        Assert.Equal("application/problem+json", rUuidInvalido.Content.Headers.ContentType?.MediaType);

        // viajeId Guid.Empty -> 400
        using var rViajeVacio = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{Guid.Empty}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rViajeVacio.StatusCode);

        // clienteId Guid.Empty -> 400
        using var rClienteVacio = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId = Guid.Empty }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rClienteVacio.StatusCode);

        // validezSegundos fuera de rango (30..3600) -> 400
        using var rValidezMenor = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId, validezSegundos = 29 }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rValidezMenor.StatusCode);
        using var rValidezMayor = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId, validezSegundos = 3601 }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rValidezMayor.StatusCode);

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
        api.Qr.ForzarConflictoGenerar = true;
        using var r409 = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, r409.StatusCode);
        Assert.Equal("application/problem+json", r409.Content.Headers.ContentType?.MediaType);
        Assert.Equal("/errores/conflicto-de-concurrencia", (await r409.LeerAsync()).GetProperty("type").GetString());
    }

    [Fact]
    public async Task ValidarQr_cumple_seguridad_idempotencia_contrato_y_codigos_de_error()
    {
        await using var api = new ApiDePrueba();

        var viajeId = Guid.NewGuid();
        var otroViajeId = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        using var anonimo = api.CreateClient();
        using var servicio = CrearCliente(api, ["viajes-be"], Guid.NewGuid(), azp: "grupo-05");
        using var cliente = CrearCliente(api, ["CLIENTE"], clienteId);
        using var operador = CrearCliente(api, ["OPERADOR"], Guid.NewGuid());

        // Sin token -> 401
        using var r401 = await anonimo.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Unauthorized, r401.StatusCode);

        // CLIENTE y OPERADOR -> 403
        using var r403Cli = await cliente.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, r403Cli.StatusCode);
        using var r403Op = await operador.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Forbidden, r403Op.StatusCode);

        // Sin Idempotency-Key -> 400
        using var rSinClave = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId }));
        Assert.Equal(HttpStatusCode.BadRequest, rSinClave.StatusCode);

        // viajeId Guid.Empty -> 400
        using var rViajeVacio = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "abc", viajeId = Guid.Empty }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, rViajeVacio.StatusCode);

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

        // Generar QR 1 y luego QR 2 para el mismo viaje -> QR 1 queda REEMPLAZADO
        using var rGen1 = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        var token1 = (await rGen1.LeerAsync()).GetProperty("token").GetString()!;

        using var rGen2 = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        var token2 = (await rGen2.LeerAsync()).GetProperty("token").GetString()!;

        // Validar QR 1 reemplazado -> 409 /errores/qr-reemplazado
        using var rReemplazado = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = token1, viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, rReemplazado.StatusCode);
        Assert.Equal("/errores/qr-reemplazado", (await rReemplazado.LeerAsync()).GetProperty("type").GetString());

        // Validar QR 2 con otro viajeId -> 422 /errores/qr-viaje-no-coincide
        using var rViajeDistinto = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = token2, viajeId = otroViajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rViajeDistinto.StatusCode);
        Assert.Equal("/errores/qr-viaje-no-coincide", (await rViajeDistinto.LeerAsync()).GetProperty("type").GetString());

        // Validar QR 2 con Idempotency-Key -> 200
        var claveVal = Guid.NewGuid().ToString();
        using var r200 = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = token2, viajeId }, claveVal));
        Assert.Equal(HttpStatusCode.OK, r200.StatusCode);

        // Reintento con misma Idempotency-Key -> mismo 200 (idempotente)
        using var rReplay = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = token2, viajeId }, claveVal));
        Assert.Equal(HttpStatusCode.OK, rReplay.StatusCode);

        // Misma Idempotency-Key con otro cuerpo -> 422 /errores/idempotency-key-reutilizada
        using var rClaveReutilizada = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "otro", viajeId }, claveVal));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rClaveReutilizada.StatusCode);
        Assert.Equal("/errores/idempotency-key-reutilizada", (await rClaveReutilizada.LeerAsync()).GetProperty("type").GetString());

        // Segunda validación con otra Idempotency-Key -> 409 /errores/qr-usado
        using var rUsado = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = token2, viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.Conflict, rUsado.StatusCode);
        Assert.Equal("application/problem+json", rUsado.Content.Headers.ContentType?.MediaType);
        Assert.Equal("/errores/qr-usado", (await rUsado.LeerAsync()).GetProperty("type").GetString());

        // QR expirado -> 422 /errores/qr-expirado
        using var rGen3 = await servicio.SendAsync(Json.Post($"/api/v1/viajes/{otroViajeId}/qr", new { clienteId }, Guid.NewGuid().ToString()));
        var token3 = (await rGen3.LeerAsync()).GetProperty("token").GetString()!;
        api.Qr.ExpirarToken(token3);
        using var rExpirado = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = token3, viajeId = otroViajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rExpirado.StatusCode);
        Assert.Equal("/errores/qr-expirado", (await rExpirado.LeerAsync()).GetProperty("type").GetString());

        // Token inexistente -> 404
        using var r404 = await servicio.SendAsync(Json.Post("/api/v1/qr/validaciones", new { token = "no-existe", viajeId }, Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.NotFound, r404.StatusCode);
        Assert.Equal("application/problem+json", r404.Content.Headers.ContentType?.MediaType);
    }

    private static HttpClient CrearCliente(ApiDePrueba api, string[] roles, Guid sub, string azp = "grupo-de-prueba")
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
}
