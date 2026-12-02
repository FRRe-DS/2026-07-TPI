using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using M8.Notificaciones.Api.Features.Documentos;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Dtos;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Tests.Notificaciones.Apoyo;
using M8.Notificaciones.Tests.Observability;
using StackExchange.Redis;

namespace M8.Notificaciones.Tests.Documentos;

[Collection(nameof(MedicionesTests))]
public sealed class DocumentosObservabilidadTests
{
    [Theory]
    [InlineData("Vigente", false, false, EstadoValidacionQr.Exito, "exito")]
    [InlineData(null, false, false, EstadoValidacionQr.NoExiste, "no_existe")]
    [InlineData("Usado", false, false, EstadoValidacionQr.YaUsado, "ya_usado")]
    [InlineData("Reemplazado", false, false, EstadoValidacionQr.Reemplazado, "reemplazado")]
    [InlineData("Vigente", true, false, EstadoValidacionQr.Expirado, "expirado")]
    [InlineData("Vigente", false, true, EstadoValidacionQr.ViajeNoCoincide, "viaje_no_coincide")]
    public async Task Qr_validar_emite_traza_y_contador_por_resultado(
        string? estadoEnRedis,
        bool expirado,
        bool otroViaje,
        EstadoValidacionQr estadoEsperado,
        string resultadoEsperado)
    {
        using var muestras = new Muestras("m8.qr.validaciones");
        using var trazas = new Trazas("m8.qr.validar");

        var viajeQr = Guid.NewGuid();
        var viajeConsulta = otroViaje ? Guid.NewGuid() : viajeQr;
        var json = estadoEnRedis is null
            ? RedisValue.Null
            : (RedisValue)JsonSerializer.Serialize(new
            {
                QrId = Guid.NewGuid(),
                ViajeId = viajeQr,
                Estado = estadoEnRedis,
                ExpiraEn = expirado ? DateTime.UtcNow.AddSeconds(-10) : DateTime.UtcNow.AddMinutes(5)
            });

        var tran = MedicionesTests.RedisProxy.Crear<ITransaction>(m => m switch
        {
            "AddCondition" => null!,
            "StringSetAsync" => Task.FromResult(true),
            "KeyDeleteAsync" => Task.FromResult(true),
            "ExecuteAsync" => Task.FromResult(true),
            _ => throw new NotSupportedException(m)
        });
        var db = MedicionesTests.RedisProxy.Crear<IDatabase>(m => m switch
        {
            "StringGetAsync" => Task.FromResult(json),
            "CreateTransaction" => tran,
            _ => throw new NotSupportedException(m)
        });
        var qr = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ => db));

        var resultado = await qr.ConsumirAsync("token-observable", viajeConsulta);

        Assert.Equal(estadoEsperado, resultado.Estado);

        var (valor, etiquetas) = Assert.Single(muestras.Valores);
        Assert.Equal(1, valor);
        Assert.Equal(resultadoEsperado, etiquetas["resultado"]);

        var span = Assert.Single(trazas.Spans);
        Assert.Equal("m8.qr.validar", span.DisplayName);
        Assert.Equal(resultadoEsperado, span.GetTagItem("m8.resultado"));
        Assert.NotEqual(ActivityStatusCode.Error, span.Status);
    }

    [Fact]
    public async Task Qr_validar_registra_error_y_resultado_fallido_si_falla_redis()
    {
        using var muestras = new Muestras("m8.qr.validaciones");
        using var trazas = new Trazas("m8.qr.validar");

        var qr = new QrService(MedicionesTests.RedisProxy.Crear<IConnectionMultiplexer>(_ =>
            throw new InvalidOperationException("redis caido")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => qr.ConsumirAsync("token-privado", Guid.NewGuid()));

        var (valor, etiquetas) = Assert.Single(muestras.Valores);
        Assert.Equal(1, valor);
        Assert.Equal("fallido", etiquetas["resultado"]);

        var span = Assert.Single(trazas.Spans);
        Assert.Equal("m8.qr.validar", span.DisplayName);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("fallido", span.GetTagItem("m8.resultado"));
    }

    [Theory]
    [InlineData(0, "generado", "no")]
    [InlineData(1, "generado", "si")]
    [InlineData(3, "error", "si")]
    public async Task ServicioComprobantes_mide_solo_estados_terminales_y_emite_traza_por_intento(
        int fallos, string resultadoEsperado, string reintentadoEsperado)
    {
        using var muestras = new Muestras("m8.comprobantes.finalizados");
        using var trazas = new Trazas("m8.comprobante.generar");

        await using var db = TestDb.Crear();
        var comprobante = new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            Motivo = MotivoComprobante.PAGO,
            Estado = EstadoComprobante.PENDIENTE,
            CreadoEn = Eventos.Momento
        };
        db.Comprobantes.Add(comprobante);
        await db.SaveChangesAsync();

        var llamadas = 0;
        var pdf = new PdfProgramable(_ =>
        {
            if (++llamadas <= fallos) throw new InvalidOperationException("fallo pdf");
            return Encoding.ASCII.GetBytes("%PDF-1.4 ok");
        });
        var opciones = Options.Create(new OpcionesDocumentos
        {
            Generacion = new OpcionesGeneracionComprobantes { MaxIntentos = 3, TamanoLote = 10 }
        });
        var servicio = new ServicioComprobantes(db, pdf, opciones, NullLogger<ServicioComprobantes>.Instance);

        var intentosEsperados = Math.Min(fallos + 1, 3);
        for (var i = 1; i <= intentosEsperados; i++)
        {
            Assert.Equal(1, await servicio.ProcesarPendientesAsync(Eventos.Momento.AddSeconds(i), default));
            if (i < intentosEsperados)
                Assert.Empty(muestras.Valores);
        }

        Assert.Equal(0, await servicio.ProcesarPendientesAsync(Eventos.Momento.AddMinutes(1), default));

        var (valor, etiquetas) = Assert.Single(muestras.Valores);
        Assert.Equal(1, valor);
        Assert.Equal(new[] { "reintentado", "resultado" }, etiquetas.Keys.Order());
        Assert.Equal(resultadoEsperado, etiquetas["resultado"]);
        Assert.Equal(reintentadoEsperado, etiquetas["reintentado"]);

        var spans = trazas.Spans.ToArray();
        Assert.Equal(intentosEsperados, spans.Length);
        Assert.Equal(resultadoEsperado, spans[^1].GetTagItem("m8.resultado"));
        Assert.Equal(reintentadoEsperado == "si", spans[^1].GetTagItem("m8.reintentado"));
    }

    [Fact]
    public async Task ServicioComprobantes_no_cuenta_finalizado_si_hay_conflicto_de_concurrencia_al_guardar()
    {
        using var muestras = new Muestras("m8.comprobantes.finalizados");
        using var trazas = new Trazas("m8.comprobante.generar");

        var interceptor = new ConflictoAlModificarComprobante();
        var opcionesDb = new DbContextOptionsBuilder<M8DbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new M8DbContext(opcionesDb);
        db.Comprobantes.Add(new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            Motivo = MotivoComprobante.PAGO,
            Estado = EstadoComprobante.PENDIENTE,
            CreadoEn = Eventos.Momento
        });
        await db.SaveChangesAsync();
        interceptor.Activo = true;

        var pdf = new PdfProgramable(_ => Encoding.ASCII.GetBytes("%PDF-1.4 ok"));
        var servicio = new ServicioComprobantes(
            db, pdf, Options.Create(new OpcionesDocumentos()), NullLogger<ServicioComprobantes>.Instance);

        Assert.Equal(0, await servicio.ProcesarPendientesAsync(Eventos.Momento.AddSeconds(1), default));
        Assert.Empty(muestras.Valores);

        var span = Assert.Single(trazas.Spans);
        Assert.Equal("conflicto", span.GetTagItem("m8.resultado"));
    }

    [Fact]
    public async Task ServicioComprobantes_registra_error_persistencia_y_no_cuenta_finalizado_si_falla_al_guardar()
    {
        using var muestras = new Muestras("m8.comprobantes.finalizados");
        using var trazas = new Trazas("m8.comprobante.generar");

        var interceptor = new ErrorAlModificarComprobante(() => new InvalidOperationException("error db"));
        var opcionesDb = new DbContextOptionsBuilder<M8DbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new M8DbContext(opcionesDb);
        db.Comprobantes.Add(new Comprobante
        {
            EventoId = Guid.NewGuid(),
            ViajeId = Guid.NewGuid(),
            ClienteId = Guid.NewGuid(),
            Motivo = MotivoComprobante.PAGO,
            Estado = EstadoComprobante.PENDIENTE,
            CreadoEn = Eventos.Momento
        });
        await db.SaveChangesAsync();
        interceptor.Activo = true;

        var pdf = new PdfProgramable(_ => Encoding.ASCII.GetBytes("%PDF-1.4 ok"));
        var servicio = new ServicioComprobantes(
            db, pdf, Options.Create(new OpcionesDocumentos()), NullLogger<ServicioComprobantes>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.ProcesarPendientesAsync(Eventos.Momento.AddSeconds(1), default));

        Assert.Empty(muestras.Valores);

        var span = Assert.Single(trazas.Spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("error_persistencia", span.GetTagItem("m8.resultado"));
    }

    private sealed class PdfProgramable(Func<Comprobante, byte[]> generar) : IComprobantePdfService
    {
        public byte[] Generar(Comprobante comprobante) => generar(comprobante);
    }

    private sealed class ConflictoAlModificarComprobante : SaveChangesInterceptor
    {
        public bool Activo { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData evento, InterceptionResult<int> resultado, CancellationToken ct = default) =>
            Activo && evento.Context!.ChangeTracker.Entries<Comprobante>().Any(e => e.State == EntityState.Modified)
                ? throw new DbUpdateConcurrencyException()
                : base.SavingChangesAsync(evento, resultado, ct);
    }

    private sealed class ErrorAlModificarComprobante(Func<Exception> crearError) : SaveChangesInterceptor
    {
        public bool Activo { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData evento, InterceptionResult<int> resultado, CancellationToken ct = default) =>
            Activo && evento.Context!.ChangeTracker.Entries<Comprobante>().Any(e => e.State == EntityState.Modified)
                ? throw crearError()
                : base.SavingChangesAsync(evento, resultado, ct);
    }

    private sealed class Muestras : IDisposable
    {
        private readonly MeterListener _listener = new();
        public ConcurrentQueue<(long Valor, Dictionary<string, object?> Etiquetas)> Valores { get; } = new();

        public Muestras(string nombre)
        {
            _listener.InstrumentPublished = (instrumento, listener) =>
            {
                if (instrumento.Name == nombre) listener.EnableMeasurementEvents(instrumento);
            };
            _listener.SetMeasurementEventCallback<long>((_, valor, tags, _) =>
                Valores.Enqueue((valor, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class Trazas : IDisposable
    {
        private readonly ActivityListener _listener;
        public ConcurrentQueue<Activity> Spans { get; } = new();

        public Trazas(string nombreEsperado)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "m8-api",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    if (a.DisplayName == nombreEsperado) Spans.Enqueue(a);
                }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public void Dispose() => _listener.Dispose();
    }
}
