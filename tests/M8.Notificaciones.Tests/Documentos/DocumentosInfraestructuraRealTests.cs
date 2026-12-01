using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using QuestPDF.Infrastructure;
using RabbitMQ.Client;
using StackExchange.Redis;
using M8.Notificaciones.Api.Features.Documentos;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Api.Features.Eventos;
using M8.Notificaciones.Api.Features.Notificaciones;
using M8.Notificaciones.Api.Infrastructure.Idempotencia;
using M8.Notificaciones.Api.Infrastructure.Mensajeria;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Tests.Notificaciones;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;

namespace M8.Notificaciones.Tests.Documentos;

/// <summary>
/// Pruebas de integración real del submódulo de Documentos (RNF-07, RNF-08, RNF-10, RNF-11):
/// validan contra Redis, PostgreSQL y RabbitMQ reales la concurrencia de QR, el reemplazo
/// atómico, el vencimiento real por TTL, la migración limpia de Comprobantes, la unicidad
/// de EventoId bajo concurrencia y el flujo asíncrono desde RabbitMQ hasta GENERADO.
/// </summary>
[Xunit.Trait("Category", "Integration")]
public sealed class DocumentosInfraestructuraRealTests
{
    static DocumentosInfraestructuraRealTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    // --------------------------------------- Redis ---------------------------------------

    private sealed class ApiConRedisReal : ApiDePrueba
    {
        private readonly IConnectionMultiplexer _redis;

        public ApiConRedisReal(IConnectionMultiplexer redis) => _redis = redis;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IConnectionMultiplexer>();
                services.AddSingleton(_redis);

                services.RemoveAll<IQrService>();
                services.AddSingleton<IQrService, QrService>();

                services.RemoveAll<IAlmacenIdempotencia>();
                services.AddSingleton<IAlmacenIdempotencia, AlmacenIdempotenciaRedis>();
            });
        }
    }

    [InfraFact(InfraestructuraRealTests.VarRedis)]
    public async Task En_Redis_real_N_validaciones_concurrentes_del_mismo_QR_dan_exactamente_un_200_y_N_menos_1_409()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable(InfraestructuraRealTests.VarRedis)!);
        var db = redis.GetDatabase();
        var almacenIdemp = new AlmacenIdempotenciaRedis(redis);
        var clavesIdemp = new ConcurrentBag<(string Ambito, string Clave)>();
        var subServicio = Guid.NewGuid().ToString();
        await using var api = new ApiConRedisReal(redis);
        using var servicio = ClienteServicioConSub(api, subServicio);

        var viajeId = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        string? tokenGenerado = null;

        try
        {
            var claveGen = RegistrarIdemp(clavesIdemp, $"qr.generar:{subServicio}");
            using var rGenerar = await servicio.SendAsync(
                Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId, validezSegundos = 120 }, claveGen));
            Assert.Equal(HttpStatusCode.Created, rGenerar.StatusCode);

            var qr = await rGenerar.LeerAsync();
            var qrId = qr.GetProperty("qrId").GetGuid();
            tokenGenerado = qr.GetProperty("token").GetString()!;

            const int concurrencia = 12;
            var largada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var tareas = Enumerable.Range(0, concurrencia).Select(async _ =>
            {
                await largada.Task;
                var claveVal = RegistrarIdemp(clavesIdemp, $"qr.validar:{subServicio}");
                using var respuesta = await servicio.SendAsync(
                    Json.Post("/api/v1/qr/validaciones", new { token = tokenGenerado, viajeId }, claveVal));
                var cuerpo = await respuesta.Content.ReadAsStringAsync();
                return (respuesta.StatusCode, respuesta.Content.Headers.ContentType?.MediaType, cuerpo);
            }).ToArray();

            largada.SetResult();
            var resultados = await Task.WhenAll(tareas);

            var exitos = resultados.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
            var conflictos = resultados.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();

            Assert.Single(exitos);
            Assert.Equal(concurrencia - 1, conflictos.Count);

            using (var docExito = JsonDocument.Parse(exitos[0].cuerpo))
            {
                Assert.Equal(qrId, docExito.RootElement.GetProperty("qrId").GetGuid());
                Assert.Equal(viajeId, docExito.RootElement.GetProperty("viajeId").GetGuid());
            }

            Assert.All(conflictos, c =>
            {
                Assert.Equal("application/problem+json", c.MediaType);
                using var doc = JsonDocument.Parse(c.cuerpo);
                Assert.Equal("/errores/qr-usado", doc.RootElement.GetProperty("type").GetString());
            });

            // En Redis: la clave vigente del viaje se eliminó y el registro quedó en Usado.
            Assert.False(await db.KeyExistsAsync($"qr:viaje:{viajeId}"));
            var registroJson = await db.StringGetAsync($"qr:token:{HashToken(tokenGenerado)}");
            Assert.True(registroJson.HasValue);
            using var docRegistro = JsonDocument.Parse(registroJson.ToString());
            Assert.Equal("Usado", docRegistro.RootElement.GetProperty("Estado").GetString());
        }
        finally
        {
            await db.KeyDeleteAsync($"qr:viaje:{viajeId}");
            if (tokenGenerado is not null)
                await db.KeyDeleteAsync($"qr:token:{HashToken(tokenGenerado)}");
            await LimpiarIdempotenciaAsync(almacenIdemp, clavesIdemp);
        }
    }

    [InfraFact(InfraestructuraRealTests.VarRedis)]
    public async Task En_Redis_real_el_reemplazo_del_QR_vigente_es_atomico_secuencial_y_bajo_concurrencia()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable(InfraestructuraRealTests.VarRedis)!);
        var db = redis.GetDatabase();
        var almacenIdemp = new AlmacenIdempotenciaRedis(redis);
        var clavesIdemp = new ConcurrentBag<(string Ambito, string Clave)>();
        var subServicio = Guid.NewGuid().ToString();
        await using var api = new ApiConRedisReal(redis);
        using var servicio = ClienteServicioConSub(api, subServicio);

        var viajeSecuencial = Guid.NewGuid();
        var viajeConcurrente = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        var tokensCreados = new List<string>();

        try
        {
            // 1. Reemplazo secuencial: el QR anterior pasa a Reemplazado y el puntero del viaje cambia al nuevo.
            using var r1 = await servicio.SendAsync(
                Json.Post($"/api/v1/viajes/{viajeSecuencial}/qr", new { clienteId, validezSegundos = 120 },
                    RegistrarIdemp(clavesIdemp, $"qr.generar:{subServicio}")));
            Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
            var token1 = (await r1.LeerAsync()).GetProperty("token").GetString()!;
            tokensCreados.Add(token1);
            Assert.Equal(HashToken(token1), (await db.StringGetAsync($"qr:viaje:{viajeSecuencial}")).ToString());

            using var r2 = await servicio.SendAsync(
                Json.Post($"/api/v1/viajes/{viajeSecuencial}/qr", new { clienteId, validezSegundos = 120 },
                    RegistrarIdemp(clavesIdemp, $"qr.generar:{subServicio}")));
            Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
            var json2 = await r2.LeerAsync();
            var qrId2 = json2.GetProperty("qrId").GetGuid();
            var token2 = json2.GetProperty("token").GetString()!;
            tokensCreados.Add(token2);
            Assert.Equal(HashToken(token2), (await db.StringGetAsync($"qr:viaje:{viajeSecuencial}")).ToString());

            using var v1 = await servicio.SendAsync(
                Json.Post("/api/v1/qr/validaciones", new { token = token1, viajeId = viajeSecuencial },
                    RegistrarIdemp(clavesIdemp, $"qr.validar:{subServicio}")));
            Assert.Equal(HttpStatusCode.Conflict, v1.StatusCode);
            Assert.Equal("/errores/qr-reemplazado", (await v1.LeerAsync()).GetProperty("type").GetString());

            using var v2 = await servicio.SendAsync(
                Json.Post("/api/v1/qr/validaciones", new { token = token2, viajeId = viajeSecuencial },
                    RegistrarIdemp(clavesIdemp, $"qr.validar:{subServicio}")));
            Assert.Equal(HttpStatusCode.OK, v2.StatusCode);
            Assert.Equal(qrId2, (await v2.LeerAsync()).GetProperty("qrId").GetGuid());

            // 2. Generaciones concurrentes para el mismo viaje: solo el ganador final es válido; el resto queda Reemplazado.
            const int generaciones = 6;
            var largada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tareasGen = Enumerable.Range(0, generaciones).Select(async _ =>
            {
                await largada.Task;
                using var resp = await servicio.SendAsync(
                    Json.Post($"/api/v1/viajes/{viajeConcurrente}/qr", new { clienteId, validezSegundos = 120 },
                        RegistrarIdemp(clavesIdemp, $"qr.generar:{subServicio}")));
                var cuerpo = await resp.Content.ReadAsStringAsync();
                return (resp.StatusCode, cuerpo);
            }).ToArray();

            largada.SetResult();
            var respuestasGen = await Task.WhenAll(tareasGen);

            var tokensConcurrentes = new List<string>();
            foreach (var (status, cuerpo) in respuestasGen)
            {
                if (status == HttpStatusCode.Created)
                {
                    using var doc = JsonDocument.Parse(cuerpo);
                    var tok = doc.RootElement.GetProperty("token").GetString()!;
                    tokensConcurrentes.Add(tok);
                    tokensCreados.Add(tok);
                }
                else
                {
                    Assert.Equal(HttpStatusCode.Conflict, status);
                    using var doc = JsonDocument.Parse(cuerpo);
                    Assert.Equal("/errores/conflicto-de-concurrencia", doc.RootElement.GetProperty("type").GetString());
                }
            }

            Assert.NotEmpty(tokensConcurrentes);

            var hashVigenteAntesDeValidar = await db.StringGetAsync($"qr:viaje:{viajeConcurrente}");
            Assert.True(hashVigenteAntesDeValidar.HasValue);

            string? tokenGanador = null;
            var validos = 0;
            var reemplazados = 0;
            foreach (var tok in tokensConcurrentes)
            {
                using var respVal = await servicio.SendAsync(
                    Json.Post("/api/v1/qr/validaciones", new { token = tok, viajeId = viajeConcurrente },
                        RegistrarIdemp(clavesIdemp, $"qr.validar:{subServicio}")));
                if (respVal.StatusCode == HttpStatusCode.OK)
                {
                    validos++;
                    tokenGanador = tok;
                }
                else
                {
                    Assert.Equal(HttpStatusCode.Conflict, respVal.StatusCode);
                    Assert.Equal("/errores/qr-reemplazado", (await respVal.LeerAsync()).GetProperty("type").GetString());
                    reemplazados++;
                }
            }

            Assert.Equal(1, validos);
            Assert.Equal(tokensConcurrentes.Count - 1, reemplazados);
            Assert.Equal(HashToken(tokenGanador!), hashVigenteAntesDeValidar.ToString());
            Assert.False(await db.KeyExistsAsync($"qr:viaje:{viajeConcurrente}"));
        }
        finally
        {
            await db.KeyDeleteAsync($"qr:viaje:{viajeSecuencial}");
            await db.KeyDeleteAsync($"qr:viaje:{viajeConcurrente}");
            foreach (var tok in tokensCreados)
                await db.KeyDeleteAsync($"qr:token:{HashToken(tok)}");
            await LimpiarIdempotenciaAsync(almacenIdemp, clavesIdemp);
        }
    }

    [InfraFact(InfraestructuraRealTests.VarRedis)]
    public async Task En_Redis_real_el_QR_vence_por_TTL_real_y_luego_responde_422_expirado()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(
            Environment.GetEnvironmentVariable(InfraestructuraRealTests.VarRedis)!);
        var db = redis.GetDatabase();
        var almacenIdemp = new AlmacenIdempotenciaRedis(redis);
        var clavesIdemp = new ConcurrentBag<(string Ambito, string Clave)>();
        var subServicio = Guid.NewGuid().ToString();
        await using var api = new ApiConRedisReal(redis);
        using var servicio = ClienteServicioConSub(api, subServicio);

        var viajeId = Guid.NewGuid();
        var clienteId = Guid.NewGuid();
        string? tokenGenerado = null;

        try
        {
            // Validez mínima permitida por el contrato OpenAPI (30 segundos).
            using var rGenerar = await servicio.SendAsync(
                Json.Post($"/api/v1/viajes/{viajeId}/qr", new { clienteId, validezSegundos = 30 },
                    RegistrarIdemp(clavesIdemp, $"qr.generar:{subServicio}")));
            Assert.Equal(HttpStatusCode.Created, rGenerar.StatusCode);

            var qr = await rGenerar.LeerAsync();
            tokenGenerado = qr.GetProperty("token").GetString()!;
            var expiraEn = qr.GetProperty("expiraEn").GetDateTimeOffset();
            var hash = HashToken(tokenGenerado);

            // Verificar TTL reales en Redis y que el token en claro nunca se usa como clave.
            var ttlViaje = await db.KeyTimeToLiveAsync($"qr:viaje:{viajeId}");
            Assert.NotNull(ttlViaje);
            Assert.True(ttlViaje.Value > TimeSpan.Zero && ttlViaje.Value <= TimeSpan.FromSeconds(30),
                $"TTL inesperado para qr:viaje: {ttlViaje}");

            var ttlRegistro = await db.KeyTimeToLiveAsync($"qr:token:{hash}");
            Assert.NotNull(ttlRegistro);
            Assert.True(ttlRegistro.Value > TimeSpan.FromHours(23) && ttlRegistro.Value <= TimeSpan.FromHours(24),
                $"TTL inesperado para qr:token: {ttlRegistro}");

            Assert.False(await db.KeyExistsAsync($"qr:token:{tokenGenerado}"));

            // Esperar a que Redis expire realmente la clave qr:viaje:{viajeId} por su TTL nativo.
            var expiroEnRedis = await EsperarAsync(
                async () => !await db.KeyExistsAsync($"qr:viaje:{viajeId}"),
                TimeSpan.FromSeconds(45));
            Assert.True(expiroEnRedis, "La clave qr:viaje no venció por TTL en Redis dentro del margen esperado.");

            // Garantizar también que el reloj UTC superó ExpiraEn (puede diferir en milisegundos).
            var restante = expiraEn - DateTimeOffset.UtcNow;
            if (restante > TimeSpan.Zero)
                await Task.Delay(restante + TimeSpan.FromMilliseconds(150));

            using var rValidar = await servicio.SendAsync(
                Json.Post("/api/v1/qr/validaciones", new { token = tokenGenerado, viajeId },
                    RegistrarIdemp(clavesIdemp, $"qr.validar:{subServicio}")));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rValidar.StatusCode);
            Assert.Equal("application/problem+json", rValidar.Content.Headers.ContentType?.MediaType);
            Assert.Equal("/errores/qr-expirado", (await rValidar.LeerAsync()).GetProperty("type").GetString());
        }
        finally
        {
            await db.KeyDeleteAsync($"qr:viaje:{viajeId}");
            if (tokenGenerado is not null)
                await db.KeyDeleteAsync($"qr:token:{HashToken(tokenGenerado)}");
            await LimpiarIdempotenciaAsync(almacenIdemp, clavesIdemp);
        }
    }

    // ------------------------------------- PostgreSQL -------------------------------------

    [InfraFact(InfraestructuraRealTests.VarPostgres)]
    public async Task En_PostgreSQL_real_migracion_limpia_de_Comprobantes_y_concurrencia_con_igual_eventoId_generan_un_solo_comprobante()
    {
        var cadena = BaseTemporal();
        await using (var db = Contexto(cadena))
            await db.Database.MigrateAsync(); // Verifica migración limpia incluyendo AjustarComprobante.

        try
        {
            // Verificar índices creados por la migración de Comprobantes en PostgreSQL.
            await using (var conn = new NpgsqlConnection(cadena))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    """SELECT indexname FROM pg_indexes WHERE tablename = 'Comprobantes'""", conn);
                var indices = new HashSet<string>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    indices.Add(reader.GetString(0));

                Assert.Contains("IX_Comprobantes_EventoId", indices);
                Assert.Contains("IX_Comprobantes_ViajeId", indices);
                Assert.Contains("IX_Comprobantes_ClienteId", indices);
                Assert.Contains("IX_Comprobantes_CreadoEn", indices);
                Assert.Contains("IX_Comprobantes_Estado", indices);
            }

            // 8 ingestas concurrentes con igual eventoId -> exactamente 1 Registrado, 7 Duplicado y 1 Comprobante.
            var clienteId = Guid.NewGuid();
            var evento = Eventos.Pago(Eventos.Cliente(id: clienteId));
            var largada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var tareasIngesta = Enumerable.Range(0, 8).Select(async _ =>
            {
                await largada.Task;
                await using var db = Contexto(cadena);
                var ingesta = new IngestaEventos(
                    db, Options.Create(new OpcionesNotificaciones()), [], TimeProvider.System,
                    NullLogger<IngestaEventos>.Instance);
                return (await ingesta.ProcesarAsync(evento, "HTTP", default)).Estado;
            }).ToArray();

            largada.SetResult();
            var estados = await Task.WhenAll(tareasIngesta);

            Assert.Equal(1, estados.Count(e => e == EstadoIngesta.Registrado));
            Assert.Equal(7, estados.Count(e => e == EstadoIngesta.Duplicado));

            Comprobante unico;
            await using (var db = Contexto(cadena))
            {
                Assert.Equal(1, await db.EventosRecibidos.CountAsync());
                unico = Assert.Single(await db.Comprobantes.ToListAsync());
                Assert.Equal(evento.EventoId, unico.EventoId);
                Assert.Equal(evento.ViajeId, unico.ViajeId);
                Assert.Equal(evento.PagoId, unico.PagoId);
                Assert.Equal(clienteId, unico.ClienteId);
                Assert.Equal(MotivoComprobante.PAGO, unico.Motivo);
                Assert.Equal(EstadoComprobante.PENDIENTE, unico.Estado);
                Assert.Equal(1534.50m, unico.MontoTotal);
                Assert.Equal("ARS", unico.Moneda);
            }

            // El índice único de PostgreSQL rechaza directamente un segundo Comprobante con igual EventoId.
            await using (var db = Contexto(cadena))
            {
                db.Comprobantes.Add(new Comprobante
                {
                    EventoId = evento.EventoId!.Value,
                    ViajeId = evento.ViajeId!.Value,
                    ClienteId = clienteId,
                    Motivo = MotivoComprobante.PAGO,
                    Estado = EstadoComprobante.PENDIENTE,
                    CreadoEn = DateTimeOffset.UtcNow
                });
                var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                var pgEx = Assert.IsType<PostgresException>(ex.InnerException);
                Assert.Equal(PostgresErrorCodes.UniqueViolation, pgEx.SqlState);
            }

            // 4 workers concurrentes de ServicioComprobantes (concurrencia optimista por Version): solo 1 confirma GENERADO.
            var largadaWorkers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var opcionesDocs = Options.Create(new OpcionesDocumentos());
            var tareasWorkers = Enumerable.Range(0, 4).Select(async _ =>
            {
                await largadaWorkers.Task;
                await using var db = Contexto(cadena);
                var servicio = new ServicioComprobantes(
                    db, new ComprobantePdfService(), opcionesDocs, NullLogger<ServicioComprobantes>.Instance);
                return await servicio.ProcesarPendientesAsync(DateTimeOffset.UtcNow, default);
            }).ToArray();

            largadaWorkers.SetResult();
            var procesados = await Task.WhenAll(tareasWorkers);

            Assert.Equal(1, procesados.Sum());
            Assert.Equal(1, procesados.Count(n => n == 1));
            Assert.Equal(3, procesados.Count(n => n == 0));

            await using (var db = Contexto(cadena))
            {
                var final = await db.Comprobantes.SingleAsync(c => c.Id == unico.Id);
                Assert.Equal(EstadoComprobante.GENERADO, final.Estado);
                Assert.NotNull(final.EmitidoEn);
                Assert.Equal($"/api/v1/comprobantes/{final.Id}/pdf", final.UrlPdf);
                Assert.Equal(1, final.Version);
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var db = Contexto(cadena);
            await db.Database.EnsureDeletedAsync();
        }
    }

    // ----------------------------- RabbitMQ + PostgreSQL reales -----------------------------

    private sealed class ApiConRabbitYDocumentos : ApiDePrueba
    {
        private readonly string? _cadenaPostgres;

        public ApiConRabbitYDocumentos(Uri amqp, string sufijo, string? cadenaPostgres)
        {
            _cadenaPostgres = cadenaPostgres;
            var usuario = Uri.UnescapeDataString(amqp.UserInfo.Split(':')[0]);
            var clave = Uri.UnescapeDataString(amqp.UserInfo.Split(':').ElementAtOrDefault(1) ?? "");

            Con("RabbitMQ:Habilitado", "true")
                .Con("RabbitMQ:Host", amqp.Host)
                .Con("RabbitMQ:Port", amqp.Port.ToString())
                .Con("RabbitMQ:User", usuario)
                .Con("RabbitMQ:Password", clave)
                .Con("RabbitMQ:Exchange", $"test.docs.eventos.{sufijo}")
                .Con("RabbitMQ:Cola", $"test.docs.m8.{sufijo}")
                .Con("RabbitMQ:ExchangeErrores", $"test.docs.m8.{sufijo}.dlx")
                .Con("RabbitMQ:ColaErrores", $"test.docs.m8.{sufijo}.dlq")
                .Con("Documentos:Generacion:Habilitado", "true")
                .Con("Documentos:Generacion:IntervaloSondeoMs", "100");
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            if (_cadenaPostgres is not null)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<DbContextOptions<M8DbContext>>();
                    services.RemoveAll<M8DbContext>();
                    services.AddDbContext<M8DbContext>(o => o.UseNpgsql(_cadenaPostgres));
                });
            }
        }
    }

    [InfraFact(InfraestructuraRealTests.VarRabbit)]
    public async Task Publicar_pago_capturado_por_RabbitMQ_crea_y_genera_comprobante_en_estado_GENERADO()
    {
        var amqp = new Uri(Environment.GetEnvironmentVariable(InfraestructuraRealTests.VarRabbit)!);
        var usaPostgresReal = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(InfraestructuraRealTests.VarPostgres));
        var cadenaPostgres = usaPostgresReal ? BaseTemporal() : null;
        var sufijo = Guid.NewGuid().ToString("N")[..8];

        var fabrica = new ConnectionFactory { Uri = amqp };
        await using var conexion = await fabrica.CreateConnectionAsync();
        await using var canal = await conexion.CreateChannelAsync();

        var exchange = $"test.docs.eventos.{sufijo}";
        var cola = $"test.docs.m8.{sufijo}";
        var exchangeErrores = $"test.docs.m8.{sufijo}.dlx";
        var colaErrores = $"test.docs.m8.{sufijo}.dlq";

        try
        {
            await using var api = new ApiConRabbitYDocumentos(amqp, sufijo, cadenaPostgres);
            using var httpAnon = api.CreateClient(); // Arranca el host, migraciones y BackgroundServices.
            var consumidor = api.Services.GetRequiredService<ConsumidorEventosRabbitMq>();
            Assert.True(
                await EsperarAsync(() => Task.FromResult(consumidor.Conectado), TimeSpan.FromSeconds(20)),
                "El consumidor de RabbitMQ no se conectó a tiempo.");

            var opcionesRabbit = api.Services.GetRequiredService<IOptions<OpcionesRabbitMq>>().Value;

            var clienteId = Guid.NewGuid();
            var evento = Eventos.Pago(Eventos.Cliente(id: clienteId));
            var cuerpo = JsonSerializer.SerializeToUtf8Bytes(evento, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var propiedades = new BasicProperties
            {
                ContentType = "application/json",
                Persistent = true,
                CorrelationId = "docs-" + sufijo
            };

            // Publicar dos veces el mismo pago.capturado (semántica at-least-once de RabbitMQ).
            await canal.BasicPublishAsync(opcionesRabbit.Exchange, "pago.capturado", false, propiedades, cuerpo);
            await canal.BasicPublishAsync(opcionesRabbit.Exchange, "pago.capturado", false, propiedades, cuerpo);

            // Esperar a que el consumidor ingeste el evento y ProcesadorComprobantes lo marque GENERADO.
            var generado = await EsperarAsync(() => api.EnScopeAsync(async sp =>
                await sp.GetRequiredService<M8DbContext>().Comprobantes
                    .AnyAsync(c => c.EventoId == evento.EventoId && c.Estado == EstadoComprobante.GENERADO)),
                TimeSpan.FromSeconds(20));
            Assert.True(generado, "El comprobante no alcanzó el estado GENERADO tras publicar pago.capturado.");

            var comprobante = await api.EnScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<M8DbContext>();
                if (usaPostgresReal)
                    Assert.True(db.Database.IsNpgsql());
                var lista = await db.Comprobantes.Where(c => c.EventoId == evento.EventoId).ToListAsync();
                var unico = Assert.Single(lista);
                var recibido = await db.EventosRecibidos.SingleAsync(e => e.EventoId == evento.EventoId);
                Assert.Equal(ConsumidorEventosRabbitMq.Via, recibido.Via);
                return unico;
            });

            Assert.Equal(EstadoComprobante.GENERADO, comprobante.Estado);
            Assert.Equal(MotivoComprobante.PAGO, comprobante.Motivo);
            Assert.Equal(evento.ViajeId, comprobante.ViajeId);
            Assert.Equal(evento.PagoId, comprobante.PagoId);
            Assert.Equal(clienteId, comprobante.ClienteId);
            Assert.NotNull(comprobante.EmitidoEn);
            Assert.Equal($"/api/v1/comprobantes/{comprobante.Id}/pdf", comprobante.UrlPdf);

            // Verificar descarga real del PDF generado desde el endpoint HTTP del cliente dueño.
            httpAnon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer", ApiDePrueba.Token(["CLIENTE"], sub: clienteId.ToString()));

            using var rPdf = await httpAnon.GetAsync($"/api/v1/comprobantes/{comprobante.Id}/pdf");
            Assert.Equal(HttpStatusCode.OK, rPdf.StatusCode);
            Assert.Equal("application/pdf", rPdf.Content.Headers.ContentType?.MediaType);
            Assert.True(rPdf.Headers.CacheControl?.NoStore);
            var pdfBytes = await rPdf.Content.ReadAsByteArrayAsync();
            Assert.True(pdfBytes.Length > 100);
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));
        }
        finally
        {
            await canal.QueueDeleteAsync(cola, ifUnused: false, ifEmpty: false);
            await canal.QueueDeleteAsync(colaErrores, ifUnused: false, ifEmpty: false);
            await canal.ExchangeDeleteAsync(exchange, ifUnused: false);
            await canal.ExchangeDeleteAsync(exchangeErrores, ifUnused: false);

            if (cadenaPostgres is not null)
            {
                NpgsqlConnection.ClearAllPools();
                await using var db = Contexto(cadenaPostgres);
                await db.Database.EnsureDeletedAsync();
            }
        }
    }

    // --------------------------------------- Apoyo ---------------------------------------

    private static HttpClient ClienteServicioConSub(ApiDePrueba api, string sub)
    {
        var cliente = api.CreateClient();
        cliente.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", ApiDePrueba.Token(["viajes-be"], sub: sub));
        return cliente;
    }

    private static string RegistrarIdemp(ConcurrentBag<(string Ambito, string Clave)> registro, string ambito)
    {
        var clave = Guid.NewGuid().ToString();
        registro.Add((ambito, clave));
        return clave;
    }

    private static async Task LimpiarIdempotenciaAsync(
        AlmacenIdempotenciaRedis almacen,
        IEnumerable<(string Ambito, string Clave)> claves)
    {
        foreach (var (ambito, clave) in claves)
            await almacen.LiberarAsync(ambito, clave, default);
    }

    private static string BaseTemporal() => new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable(InfraestructuraRealTests.VarPostgres))
    {
        Database = "m8_docs_test_" + Guid.NewGuid().ToString("N")[..12]
    }.ConnectionString;

    private static M8DbContext Contexto(string cadena) =>
        new(new DbContextOptionsBuilder<M8DbContext>().UseNpgsql(cadena).Options);

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static async Task<bool> EsperarAsync(Func<Task<bool>> condicion, TimeSpan maximo)
    {
        var limite = DateTime.UtcNow + maximo;
        while (DateTime.UtcNow < limite)
        {
            if (await condicion()) return true;
            await Task.Delay(200);
        }
        return await condicion();
    }
}
