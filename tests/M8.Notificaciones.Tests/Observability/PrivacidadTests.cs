using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using M8.Notificaciones.Api.Features.Documentos;
using M8.Notificaciones.Api.Features.Documentos.Controllers;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Api.Features.Eventos;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;
using M8.Notificaciones.Api.Features.Notificaciones.Entities;
using M8.Notificaciones.Api.Infrastructure.Observability;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using StackExchange.Redis;

namespace M8.Notificaciones.Tests.Observability;

[Collection(nameof(MedicionesTests))]
public class PrivacidadTests
{
    [Fact]
    public async Task La_exportacion_omite_identificadores_excepciones_y_logs_generales()
    {
        const string privado = "NO_EXPORTAR";
        var spans = new Captura<Activity, SpanCapturado>(s => new(s.DisplayName, s.TraceId, s.SpanId, s.ParentSpanId,
            s.TraceStateString, s.Parent?.TraceStateString, s.Events.Any(), s.TagObjects.ToDictionary(t => t.Key, t => t.Value)));
        var logs = new Captura<LogRecord, LogRecord>(l => l);
        var builder = WebApplication.CreateBuilder();
        // A diferencia de TestServer, Kestrel espera las solicitudes en curso al detenerse.
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Configuration["Observabilidad:Habilitada"] = "true";
        builder.AddObservabilidadM8();
        builder.Services.AddOpenTelemetry().WithTracing(t => t.AddProcessor(spans));
        builder.Logging.AddOpenTelemetry(o => o.AddProcessor(logs));
        await using var app = builder.Build();
        app.MapGet("/seguro/{id}", async (ILogger<PrivacidadTests> logger, Telemetria telemetria) =>
        {
            using var scope = logger.BeginScope(new Dictionary<string, object> { ["RequestId"] = privado });
            logger.LogError(new InvalidOperationException(privado), "Mensaje de otra categoría: {Privado}", privado);
            var redis = MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => throw new InvalidOperationException(privado));
            try { await new QrService(redis, telemetria).GenerarAsync(Guid.NewGuid(), Guid.NewGuid(), 60); }
            catch (InvalidOperationException) { return Results.StatusCode(503); }
            return Results.Ok();
        });
        await app.StartAsync();
        using var cliente = new HttpClient(new SocketsHttpHandler { ActivityHeadersPropagator = null })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        using var solicitud = new HttpRequestMessage(HttpMethod.Get, $"/seguro/{privado}?token={privado}");
        solicitud.Headers.Add("traceparent", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");
        solicitud.Headers.Add("tracestate", $"externo={privado}");
        solicitud.Headers.Add("baggage", $"externo={privado}");
        solicitud.Headers.Add("Authorization", $"Bearer {privado}");
        using var respuesta = await cliente.SendAsync(solicitud);
        Assert.Equal(503, (int)respuesta.StatusCode);
        using var sinRuta = await cliente.GetAsync($"/no-existe/{privado}?token={privado}");
        Assert.Equal(404, (int)sinRuta.StatusCode);
        await app.StopAsync();

        var log = Assert.Single(logs.Items);
        Assert.Equal(typeof(Telemetria).FullName, log.CategoryName);
        Assert.Null(log.Exception);
        Assert.DoesNotContain(privado, string.Join(' ', log.Attributes!));
        var qr = Assert.Single(spans.Items, s => s.DisplayName == "m8.qr.generar");
        var http = Assert.Single(spans.Items, s => s.Tags.GetValueOrDefault("http.route") as string == "/seguro/{id}");
        Assert.Equal($"externo={privado}", qr.EstadoPadre);
        Assert.Equal("0123456789abcdef0123456789abcdef", http.TraceId.ToString());
        Assert.Equal(http.SpanId, qr.ParentSpanId);
        Assert.Equal(http.TraceId, qr.TraceId);
        Assert.Equal(qr.TraceId, log.TraceId);
        Assert.Equal(qr.SpanId, log.SpanId);
        Assert.Contains(spans.Items, s => s.DisplayName == "HTTP sin ruta");
        Assert.All(spans.Items, span =>
        {
            Assert.True(string.IsNullOrEmpty(span.Estado));
            Assert.False(span.TieneEventos);
            Assert.DoesNotContain(privado, span.DisplayName);
            Assert.DoesNotContain(privado, string.Join(' ', span.Tags));
        });
    }

    [Fact]
    public async Task El_exportador_ignora_logs_comunes_aunque_la_configuracion_los_habilite()
    {
        const string privado = "NO_EXPORTAR_LOG_GENERAL";
        var cuerpos = new ConcurrentQueue<string>();
        var receptor = WebApplication.CreateBuilder();
        receptor.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        await using var colector = receptor.Build();
        colector.MapPost("/opentelemetry.proto.collector.logs.v1.LogsService/Export", async (HttpContext http) =>
        {
            using var datos = new MemoryStream();
            await http.Request.Body.CopyToAsync(datos);
            cuerpos.Enqueue(Encoding.UTF8.GetString(datos.ToArray()));
            http.Response.ContentType = "application/grpc";
            await http.Response.Body.WriteAsync(new byte[5]); // respuesta gRPC con protobuf vacío
            http.Response.AppendTrailer("grpc-status", "0");
        });
        await colector.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Observabilidad:Habilitada"] = "true";
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = colector.Urls.Single();
        builder.Configuration[$"Logging:OpenTelemetry:LogLevel:{typeof(PrivacidadTests).FullName}"] = "Trace";
        builder.AddObservabilidadM8();
        await using (var app = builder.Build())
        {
            app.Services.GetRequiredService<ILogger<PrivacidadTests>>().LogError("No exportar: {Dato}", privado);
            var log = app.Services.GetRequiredService<ILogger<Telemetria>>();
            log.LogWarning("QR: generación fallida en {Etapa}", privado);
            log.LogWarning("Evento nuevo en la categoría dedicada: {Dato}", privado);
            log.LogWarning("Notificaciones: intento fallido; estado {Estado}", EstadoNotificacion.FALLIDA);
            log.LogWarning("RabbitMQ: evento rechazado ({Estado})", EstadoIngesta.Invalido);
            var redis = MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => throw new InvalidOperationException(privado));
            var qr = new QrService(redis, app.Services.GetRequiredService<Telemetria>());
            await Assert.ThrowsAsync<InvalidOperationException>(() => qr.GenerarAsync(Guid.NewGuid(), Guid.NewGuid(), 60));
        }

        var exportado = string.Concat(cuerpos);
        Assert.Contains("QR: generación fallida en redis", exportado);
        Assert.Contains("Notificaciones: intento fallido; estado FALLIDA", exportado);
        Assert.Contains("RabbitMQ: evento rechazado (Invalido)", exportado);
        Assert.DoesNotContain(privado, exportado);
    }

    [Fact]
    public async Task Validacion_qr_y_generacion_de_comprobantes_no_exportan_tokens_ni_excepciones_en_logs_ni_trazas_otlp()
    {
        const string tokenSecreto = "QR_TOKEN_SECRETO_NO_EXPORTAR_991";
        const string secretoPdf = "DATO_COMPROBANTE_SECRETO_NO_EXPORTAR_992";
        const string secretoPersistencia = "DATO_PERSISTENCIA_SECRETO_NO_EXPORTAR_993";

        var logsExportados = new ConcurrentQueue<string>();
        var trazasExportadas = new ConcurrentQueue<string>();
        var metricasExportadas = new ConcurrentQueue<string>();
        await using var colector = await IniciarColectorOtlpAsync(logsExportados, trazasExportadas, metricasExportadas);

        var spans = new Captura<Activity, SpanCapturado>(s => new(s.DisplayName, s.TraceId, s.SpanId, s.ParentSpanId,
            s.TraceStateString, s.Parent?.TraceStateString, s.Events.Any(), s.TagObjects.ToDictionary(t => t.Key, t => t.Value)));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Configuration["Observabilidad:Habilitada"] = "true";
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = colector.Urls.Single();
        builder.Configuration[$"Logging:OpenTelemetry:LogLevel:{typeof(ServicioComprobantes).FullName}"] = "Trace";
        builder.AddObservabilidadM8();
        builder.Services.AddOpenTelemetry().WithTracing(t => t.AddProcessor(spans));

        await using (var app = builder.Build())
        {
            await app.StartAsync();
            var telemetria = app.Services.GetRequiredService<Telemetria>();
            var logTelemetria = app.Services.GetRequiredService<ILogger<Telemetria>>();

            // Intentos indebidos en la categoría dedicada deben ser bloqueados por LogSeguro.
            logTelemetria.LogWarning("Comprobantes: generación fallida; estado {Estado}", tokenSecreto);
            logTelemetria.LogWarning(new InvalidOperationException(tokenSecreto), "QR: validación fallida en redis");
            logTelemetria.LogError(new InvalidOperationException(secretoPersistencia), "Comprobantes: no se pudo persistir el resultado");

            // 1. QrService.ConsumirAsync exitoso y con error de Redis que contiene el token en la excepción.
            var viajeId = Guid.NewGuid();
            var jsonVigente = JsonSerializer.Serialize(new
            {
                QrId = Guid.NewGuid(),
                ViajeId = viajeId,
                Estado = "Vigente",
                ExpiraEn = DateTime.UtcNow.AddMinutes(5)
            });
            var tranOk = MedicionesTests.RedisProxy.Crear<ITransaction>(m => m switch
            {
                "AddCondition" => null!,
                "StringSetAsync" => Task.FromResult(true),
                "KeyDeleteAsync" => Task.FromResult(true),
                "ExecuteAsync" => Task.FromResult(true),
                _ => throw new NotSupportedException(m)
            });
            var dbOk = MedicionesTests.RedisProxy.Crear<IDatabase>(m => m switch
            {
                "StringGetAsync" => Task.FromResult((RedisValue)jsonVigente),
                "CreateTransaction" => tranOk,
                _ => throw new NotSupportedException(m)
            });
            var qrOk = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => dbOk), telemetria);
            var validacion = await qrOk.ConsumirAsync(tokenSecreto, viajeId);
            Assert.Equal(M8.Notificaciones.Api.Features.Documentos.Dtos.EstadoValidacionQr.Exito, validacion.Estado);

            var redisError = MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ =>
                throw new InvalidOperationException($"fallo redis para {tokenSecreto}"));
            var qrError = new QrService(redisError, telemetria);
            await Assert.ThrowsAsync<InvalidOperationException>(() => qrError.ConsumirAsync(tokenSecreto, viajeId));

            // 2. ServicioComprobantes con fallos (PENDIENTE -> ERROR) que llevan secretos en la excepción y un éxito (GENERADO).
            await using var db = TestDb.Crear();
            var compFalla = new Comprobante
            {
                EventoId = Guid.NewGuid(),
                ViajeId = viajeId,
                ClienteId = Guid.NewGuid(),
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.PENDIENTE,
                CreadoEn = Eventos.Momento
            };
            var compOk = new Comprobante
            {
                EventoId = Guid.NewGuid(),
                ViajeId = viajeId,
                ClienteId = Guid.NewGuid(),
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.PENDIENTE,
                CreadoEn = Eventos.Momento.AddSeconds(1)
            };
            db.Comprobantes.AddRange(compFalla, compOk);
            await db.SaveChangesAsync();

            var opciones = Options.Create(new OpcionesDocumentos
            {
                Generacion = new OpcionesGeneracionComprobantes { MaxIntentos = 2, TamanoLote = 10 }
            });
            var pdfService = new PdfFalso(c => c.Id == compFalla.Id
                ? throw new InvalidOperationException($"pdf roto: {secretoPdf}")
                : Encoding.ASCII.GetBytes("%PDF-1.4 ok"));
            var servicioComprobantes = new ServicioComprobantes(
                db, pdfService, opciones, app.Services.GetRequiredService<ILogger<ServicioComprobantes>>(), telemetria);

            await servicioComprobantes.ProcesarPendientesAsync(Eventos.Momento.AddSeconds(5), default);
            await servicioComprobantes.ProcesarPendientesAsync(Eventos.Momento.AddSeconds(10), default);

            // 3. Error de persistencia en ServicioComprobantes con secreto en la excepción: debe exportar log seguro sin el secreto.
            var interceptor = new ErrorPersistenciaComprobante(secretoPersistencia);
            await using var dbError = new M8DbContext(new DbContextOptionsBuilder<M8DbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .AddInterceptors(interceptor)
                .Options);
            dbError.Comprobantes.Add(new Comprobante
            {
                EventoId = Guid.NewGuid(),
                ViajeId = viajeId,
                ClienteId = Guid.NewGuid(),
                Motivo = MotivoComprobante.PAGO,
                Estado = EstadoComprobante.PENDIENTE,
                CreadoEn = Eventos.Momento
            });
            await dbError.SaveChangesAsync();
            interceptor.Activo = true;
            var servicioDbError = new ServicioComprobantes(
                dbError, new PdfFalso(_ => Encoding.ASCII.GetBytes("%PDF-1.4 ok")), opciones,
                app.Services.GetRequiredService<ILogger<ServicioComprobantes>>(), telemetria);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                servicioDbError.ProcesarPendientesAsync(Eventos.Momento.AddSeconds(15), default));

            await app.StopAsync();
        }

        var logsOtlp = string.Concat(logsExportados);
        var trazasOtlp = string.Concat(trazasExportadas);
        var metricasOtlp = string.Concat(metricasExportadas);

        Assert.Contains("QR: validación fallida en redis", logsOtlp);
        Assert.Contains("Comprobantes: generación fallida; estado PENDIENTE", logsOtlp);
        Assert.Contains("Comprobantes: generación fallida; estado ERROR", logsOtlp);
        Assert.Contains("Comprobantes: no se pudo persistir el resultado", logsOtlp);
        Assert.Contains("m8.qr.validar", trazasOtlp);
        Assert.Contains("m8.comprobante.generar", trazasOtlp);
        Assert.Contains("m8.qr.validaciones", metricasOtlp);
        Assert.Contains("m8.comprobantes.finalizados", metricasOtlp);

        foreach (var secreto in new[] { tokenSecreto, secretoPdf, secretoPersistencia })
        {
            Assert.DoesNotContain(secreto, logsOtlp);
            Assert.DoesNotContain(secreto, trazasOtlp);
            Assert.DoesNotContain(secreto, metricasOtlp);
        }

        Assert.Contains(spans.Items, s => s.DisplayName == "m8.qr.validar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "exito"));
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.qr.validar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "fallido"));
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.comprobante.generar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "generado"));
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.comprobante.generar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "error"));
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.comprobante.generar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "error_persistencia"));
        Assert.All(spans.Items, span =>
        {
            Assert.True(string.IsNullOrEmpty(span.Estado));
            Assert.False(span.TieneEventos);
            var textoTags = string.Join(' ', span.Tags);
            foreach (var secreto in new[] { tokenSecreto, secretoPdf, secretoPersistencia })
            {
                Assert.DoesNotContain(secreto, span.DisplayName);
                Assert.DoesNotContain(secreto, textoTags);
            }
        });
    }

    [Fact]
    public async Task Reenvio_de_comprobante_y_validacion_qr_por_HTTP_no_exportan_tokens_ni_contactos_en_logs_ni_trazas_otlp()
    {
        const string emailSecreto = "contacto.secreto.reenvio@ejemplo.test";
        const string telefonoSecreto = "+5493624999111";

        var logsExportados = new ConcurrentQueue<string>();
        var trazasExportadas = new ConcurrentQueue<string>();
        var metricasExportadas = new ConcurrentQueue<string>();
        await using var colector = await IniciarColectorOtlpAsync(logsExportados, trazasExportadas, metricasExportadas);

        var spans = new Captura<Activity, SpanCapturado>(s => new(s.DisplayName, s.TraceId, s.SpanId, s.ParentSpanId,
            s.TraceStateString, s.Parent?.TraceStateString, s.Events.Any(), s.TagObjects.ToDictionary(t => t.Key, t => t.Value)));

        string tokenQrGenerado;
        var clienteId = Guid.NewGuid();
        var viajeId = Guid.NewGuid();
        var comprobanteId = Guid.NewGuid();
        await using (var api = new ApiConObservabilidadDocumentos(colector.Urls.Single(), spans))
        {
            await api.EnScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<M8DbContext>();
                db.Comprobantes.Add(new Comprobante
                {
                    Id = comprobanteId,
                    EventoId = Guid.NewGuid(),
                    ViajeId = viajeId,
                    ClienteId = clienteId,
                    Motivo = MotivoComprobante.PAGO,
                    Estado = EstadoComprobante.PENDIENTE,
                    CreadoEn = Eventos.Momento
                });
                db.ContactosDestinatarios.Add(new ContactoDestinatario
                {
                    UsuarioId = clienteId,
                    Email = emailSecreto,
                    Telefono = telefonoSecreto,
                    ActualizadoEn = Eventos.Momento
                });
                await db.SaveChangesAsync();
                return 0;
            });

            // 1. Generar comprobante vía ServicioComprobantes resuelto desde DI (debe emitir traza m8.comprobante.generar).
            Assert.Equal(1, await api.ProcesarComprobantesAsync(Eventos.Momento.AddSeconds(1)));

            using var servicio = api.ClienteServicio();
            using var cliente = api.CreateClient();
            cliente.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", ApiDePrueba.Token(["CLIENTE"], sub: clienteId.ToString()));

            // 2. Generar QR (QrService real con Redis en memoria) y validarlo dos veces (200 y 409).
            using var rQr = await servicio.SendAsync(
                Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId, validezSegundos = 120 }, Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Created, rQr.StatusCode);
            tokenQrGenerado = (await rQr.LeerAsync()).GetProperty("token").GetString()!;

            using var rValOk = await servicio.SendAsync(
                Json.Post("/api/v1/qr/validaciones", new { token = tokenQrGenerado, viajeId }, Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.OK, rValOk.StatusCode);

            using var rValUsado = await servicio.SendAsync(
                Json.Post("/api/v1/qr/validaciones", new { token = tokenQrGenerado, viajeId }, Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Conflict, rValUsado.StatusCode);

            // 3. Descargar PDF y reenviar comprobante por EMAIL y SMS, despachando con error (con contacto) y luego éxito.
            using var rPdf = await cliente.GetAsync($"/api/v1/comprobantes/{comprobanteId}/pdf");
            Assert.Equal(HttpStatusCode.OK, rPdf.StatusCode);

            using var rReenvioEmail = await cliente.SendAsync(
                Json.Post($"/api/v1/comprobantes/{comprobanteId}/reenvios", new { canal = "EMAIL" }, Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Accepted, rReenvioEmail.StatusCode);

            using var rReenvioSms = await cliente.SendAsync(
                Json.Post($"/api/v1/comprobantes/{comprobanteId}/reenvios", new { canal = "SMS" }, Guid.NewGuid().ToString()));
            Assert.Equal(HttpStatusCode.Accepted, rReenvioSms.StatusCode);

            api.Proveedor.Falla = m => $"fallo proveedor hacia {m.Contacto}";
            Assert.Equal(2, await api.DespacharAsync(DateTimeOffset.UtcNow.AddSeconds(1)));

            api.Proveedor.Falla = _ => null;
            Assert.Equal(2, await api.DespacharAsync(DateTimeOffset.UtcNow.AddMinutes(5)));
        }

        var logsOtlp = string.Concat(logsExportados);
        var trazasOtlp = string.Concat(trazasExportadas);
        var metricasOtlp = string.Concat(metricasExportadas);

        // Confirmar que OTLP exportó señales reales (evitar falsos positivos sobre buffers vacíos).
        Assert.Contains("Notificaciones: intento fallido; estado PENDIENTE", logsOtlp);
        Assert.Contains("m8.qr.generar", trazasOtlp);
        Assert.Contains("m8.qr.validar", trazasOtlp);
        Assert.Contains("m8.comprobante.generar", trazasOtlp);
        Assert.Contains("m8.qr.finalizadas", metricasOtlp);
        Assert.Contains("m8.qr.validaciones", metricasOtlp);
        Assert.Contains("m8.comprobantes.finalizados", metricasOtlp);

        // Ningún token QR, contacto de reenvío ni identificador de ruta/entidad debe exportarse.
        var secretos = new[]
        {
            tokenQrGenerado, emailSecreto, telefonoSecreto,
            clienteId.ToString(), viajeId.ToString(), comprobanteId.ToString()
        };
        foreach (var secreto in secretos)
        {
            Assert.DoesNotContain(secreto, logsOtlp);
            Assert.DoesNotContain(secreto, trazasOtlp);
            Assert.DoesNotContain(secreto, metricasOtlp);
        }

        Assert.Contains(spans.Items, s => s.DisplayName == "m8.qr.generar");
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.qr.validar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "exito"));
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.qr.validar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "ya_usado"));
        Assert.Contains(spans.Items, s => s.DisplayName == "m8.comprobante.generar" && Equals(s.Tags.GetValueOrDefault("m8.resultado"), "generado"));
        Assert.All(spans.Items, span =>
        {
            Assert.True(string.IsNullOrEmpty(span.Estado));
            Assert.False(span.TieneEventos);
            var textoTags = string.Join(' ', span.Tags);
            foreach (var secreto in secretos)
            {
                Assert.DoesNotContain(secreto, span.DisplayName);
                Assert.DoesNotContain(secreto, textoTags);
            }
        });
    }

    private static async Task<WebApplication> IniciarColectorOtlpAsync(
        ConcurrentQueue<string> logsExportados,
        ConcurrentQueue<string> trazasExportadas,
        ConcurrentQueue<string> metricasExportadas)
    {
        var receptor = WebApplication.CreateBuilder();
        receptor.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        var colector = receptor.Build();

        static async Task RecibirAsync(HttpContext http, ConcurrentQueue<string> destino)
        {
            using var datos = new MemoryStream();
            await http.Request.Body.CopyToAsync(datos);
            destino.Enqueue(Encoding.UTF8.GetString(datos.ToArray()));
            http.Response.ContentType = "application/grpc";
            await http.Response.Body.WriteAsync(new byte[5]);
            http.Response.AppendTrailer("grpc-status", "0");
        }

        colector.MapPost("/opentelemetry.proto.collector.logs.v1.LogsService/Export",
            (HttpContext http) => RecibirAsync(http, logsExportados));
        colector.MapPost("/opentelemetry.proto.collector.trace.v1.TraceService/Export",
            (HttpContext http) => RecibirAsync(http, trazasExportadas));
        colector.MapPost("/opentelemetry.proto.collector.metrics.v1.MetricsService/Export",
            (HttpContext http) => RecibirAsync(http, metricasExportadas));

        await colector.StartAsync();
        return colector;
    }

    private sealed class PdfFalso(Func<Comprobante, byte[]> generar) : IComprobantePdfService
    {
        public byte[] Generar(Comprobante comprobante) => generar(comprobante);
    }

    private sealed class ErrorPersistenciaComprobante(string secreto) : SaveChangesInterceptor
    {
        public bool Activo { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData evento, InterceptionResult<int> resultado, CancellationToken ct = default) =>
            Activo && evento.Context!.ChangeTracker.Entries<Comprobante>().Any(e => e.State == EntityState.Modified)
                ? throw new InvalidOperationException($"fallo db: {secreto}")
                : base.SavingChangesAsync(evento, resultado, ct);
    }

    private sealed class ApiConObservabilidadDocumentos : ApiDePrueba
    {
        private readonly BaseProcessor<Activity> _capturaSpans;
        private readonly IConnectionMultiplexer _redisMemoria = CrearRedisEnMemoria();

        public ApiConObservabilidadDocumentos(string endpointOtlp, BaseProcessor<Activity> capturaSpans)
        {
            _capturaSpans = capturaSpans;
            Con("Observabilidad:Habilitada", "true")
                .Con("OTEL_EXPORTER_OTLP_ENDPOINT", endpointOtlp)
                .Con($"Logging:OpenTelemetry:LogLevel:{typeof(DocumentosController).FullName}", "Trace")
                .Con($"Logging:OpenTelemetry:LogLevel:{typeof(ServicioComprobantes).FullName}", "Trace");
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddOpenTelemetry().WithTracing(t => t.AddProcessor(_capturaSpans));
                services.RemoveAll<IConnectionMultiplexer>();
                services.AddSingleton(_redisMemoria);
                services.RemoveAll<IQrService>();
                services.AddSingleton<IQrService, QrService>();
            });
        }

        private static IConnectionMultiplexer CrearRedisEnMemoria()
        {
            var datos = new ConcurrentDictionary<string, RedisValue>();
            var db = RedisMemoriaProxy.CrearDb(datos);
            return MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db);
        }
    }

    /// <summary>Proxy liviano de IDatabase/ITransaction en memoria para ejercitar el QrService real sin Redis externo.</summary>
    public class RedisMemoriaProxy : System.Reflection.DispatchProxy
    {
        private Func<string, object?[]?, object?> _invocar = null!;

        public static IDatabase CrearDb(ConcurrentDictionary<string, RedisValue> datos)
        {
            var proxy = Create<IDatabase, RedisMemoriaProxy>();
            ((RedisMemoriaProxy)(object)proxy)._invocar = (metodo, args) => metodo switch
            {
                "StringGetAsync" => Task.FromResult(datos.TryGetValue(args![0]!.ToString()!, out var v) ? v : RedisValue.Null),
                "CreateTransaction" => CrearTransaccion(datos),
                _ => throw new NotSupportedException(metodo)
            };
            return proxy;
        }

        private static ITransaction CrearTransaccion(ConcurrentDictionary<string, RedisValue> datos)
        {
            var ops = new List<Action>();
            var proxy = Create<ITransaction, RedisMemoriaProxy>();
            ((RedisMemoriaProxy)(object)proxy)._invocar = (metodo, args) => metodo switch
            {
                "AddCondition" => null,
                "StringSetAsync" => Registrar(ops, () => datos[args![0]!.ToString()!] = (RedisValue)args[1]!),
                "KeyDeleteAsync" => Registrar(ops, () => datos.TryRemove(args![0]!.ToString()!, out _)),
                "ExecuteAsync" => Ejecutar(ops),
                _ => throw new NotSupportedException(metodo)
            };
            return proxy;
        }

        private static Task<bool> Registrar(List<Action> ops, Action op)
        {
            ops.Add(op);
            return Task.FromResult(true);
        }

        private static Task<bool> Ejecutar(List<Action> ops)
        {
            foreach (var op in ops) op();
            return Task.FromResult(true);
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            _invocar(targetMethod!.Name, args);
    }

    private sealed record SpanCapturado(string DisplayName, ActivityTraceId TraceId, ActivitySpanId SpanId,
        ActivitySpanId ParentSpanId, string? Estado, string? EstadoPadre, bool TieneEventos, Dictionary<string, object?> Tags);

    private sealed class Captura<T, TMuestra>(Func<T, TMuestra> tomarMuestra) : BaseProcessor<T> where T : class
    {
        public ConcurrentQueue<TMuestra> Items { get; } = new();
        public override void OnEnd(T dato) => Items.Enqueue(tomarMuestra(dato));
    }
}
