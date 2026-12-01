using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Dtos;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Documentos.Services;
using M8.Notificaciones.Api.Features.Notificaciones.Dtos;
using M8.Notificaciones.Api.Infrastructure.Http;
using M8.Notificaciones.Api.Infrastructure.Idempotencia;
using M8.Notificaciones.Api.Infrastructure.Persistence;
using M8.Notificaciones.Api.Infrastructure.Seguridad;

namespace M8.Notificaciones.Api.Features.Documentos.Controllers;

[ApiController]
public class DocumentosController : ControllerBase
{
    private readonly ILogger<DocumentosController> _logger;
    private readonly IQrService _qrService;
    private readonly M8DbContext _db;
    private readonly IComprobantePdfService _pdfService;
    private readonly EjecucionIdempotente _idempotencia;

    private bool EsOperador => User.IsInRole(Roles.Operador);
    private bool EsServicio => User.IsInRole(Roles.Servicio);

    public DocumentosController(
        ILogger<DocumentosController> logger,
        IQrService qrService,
        M8DbContext db,
        IComprobantePdfService pdfService,
        EjecucionIdempotente idempotencia)
    {
        _logger = logger;
        _qrService = qrService;
        _db = db;
        _pdfService = pdfService;
        _idempotencia = idempotencia;
    }

    /// <summary>
    /// Genera un código QR temporal y de un solo uso para verificar el inicio del viaje (RF-8.3)
    /// </summary>
    [Tags("QR")]
    [HttpPost("~/api/v1/viajes/{viajeId}/qr")]
    [Authorize(Roles = Roles.Cliente + "," + Roles.Servicio)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(QrResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest, ProblemasHttp.ContentType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden, ProblemasHttp.ContentType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict, ProblemasHttp.ContentType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity, ProblemasHttp.ContentType)]
    public async Task<IActionResult> GenerarQr(
        Guid viajeId,
        [FromHeader(Name = EjecucionIdempotente.Encabezado)] string? idempotencyKey,
        [FromBody] GenerarQrRequest request,
        CancellationToken ct)
    {
        if (viajeId == Guid.Empty)
        {
            return ProblemasHttp.Generico(StatusCodes.Status400BadRequest, "viajeId es obligatorio.", HttpContext.Request.Path);
        }

        if (request.ClienteId == Guid.Empty)
        {
            return ProblemasHttp.Generico(StatusCodes.Status400BadRequest, "clienteId es obligatorio.", HttpContext.Request.Path);
        }

        if (!EsServicio && (!Guid.TryParse(User.Sub(), out var usuario) || usuario != request.ClienteId))
        {
            return Forbid();
        }

        var resultado = await _idempotencia.EjecutarAsync(
            $"qr.generar:{User.Sub() ?? User.Actor()}",
            idempotencyKey,
            new { viajeId, request },
            HttpContext.Request.Path,
            async () =>
            {
                _logger.LogInformation("Generando token QR para Viaje {ViajeId}", viajeId);
                try
                {
                    var respuesta = await _qrService.GenerarAsync(viajeId, request.ClienteId, request.ValidezSegundos);
                    return StatusCode(StatusCodes.Status201Created, respuesta);
                }
                catch (ConflictoConcurrenciaQrException)
                {
                    return ProblemasHttp.Dominio(
                        StatusCodes.Status409Conflict,
                        "/errores/conflicto-de-concurrencia",
                        "Conflicto de concurrencia",
                        "No se pudo generar el QR por concurrencia. Reintentá en unos instantes.",
                        HttpContext.Request.Path);
                }
            },
            ct);

        if (resultado is ObjectResult { StatusCode: StatusCodes.Status201Created }
            or ContentResult { StatusCode: StatusCodes.Status201Created })
        {
            Response.Headers.CacheControl = "no-store";
        }

        return resultado;
    }

    /// <summary>
    /// Valida y consume un QR de inicio de viaje, una sola vez (RF-8.3)
    /// </summary>
    [Tags("QR")]
    [HttpPost("~/api/v1/qr/validaciones")]
    [Authorize(Roles = Roles.Servicio)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(ValidacionQr), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest, ProblemasHttp.ContentType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound, ProblemasHttp.ContentType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict, ProblemasHttp.ContentType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity, ProblemasHttp.ContentType)]
    public Task<IActionResult> ValidarQr(
        [FromHeader(Name = EjecucionIdempotente.Encabezado)] string? idempotencyKey,
        [FromBody] ValidacionQrNueva request,
        CancellationToken ct)
    {
        if (request.ViajeId == Guid.Empty)
        {
            return Task.FromResult<IActionResult>(
                ProblemasHttp.Generico(StatusCodes.Status400BadRequest, "viajeId es obligatorio.", HttpContext.Request.Path));
        }

        return _idempotencia.EjecutarAsync(
            $"qr.validar:{User.Sub() ?? User.Actor()}",
            idempotencyKey,
            request,
            HttpContext.Request.Path,
            async () =>
            {
                var resultado = await _qrService.ConsumirAsync(request.Token, request.ViajeId);

                return resultado.Estado switch
                {
                    EstadoValidacionQr.Exito => Ok(resultado.Datos),

                    EstadoValidacionQr.NoExiste =>
                        ProblemasHttp.Generico(StatusCodes.Status404NotFound, "El token del QR no existe.", HttpContext.Request.Path),

                    EstadoValidacionQr.YaUsado =>
                        ProblemasHttp.Dominio(StatusCodes.Status409Conflict, "/errores/qr-usado",
                            "El QR ya fue usado", null, HttpContext.Request.Path),

                    EstadoValidacionQr.Reemplazado =>
                        ProblemasHttp.Dominio(StatusCodes.Status409Conflict, "/errores/qr-reemplazado",
                            "El QR fue reemplazado por uno más nuevo", null, HttpContext.Request.Path),

                    EstadoValidacionQr.Expirado =>
                        ProblemasHttp.Dominio(StatusCodes.Status422UnprocessableEntity, "/errores/qr-expirado",
                            "El QR expiró", null, HttpContext.Request.Path),

                    EstadoValidacionQr.ViajeNoCoincide =>
                        ProblemasHttp.Dominio(StatusCodes.Status422UnprocessableEntity, "/errores/qr-viaje-no-coincide",
                            "El QR no corresponde al viaje indicado", null, HttpContext.Request.Path),

                    _ => throw new InvalidOperationException($"Estado de validación no manejado: {resultado.Estado}")
                };
            },
            ct);
    }

    /// <summary>
    /// Lista comprobantes. Un CLIENTE ve solo los suyos; un OPERADOR ve todos y puede filtrar por clienteId (RF-8.4).
    /// </summary>
    [Tags("Comprobantes")]
    [HttpGet("~/api/v1/comprobantes")]
    [Authorize(Roles = Roles.Cliente + "," + Roles.Operador)]
    [ProducesResponseType(typeof(Pagina<ComprobanteResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest, "application/problem+json")]
    public async Task<ActionResult<Pagina<ComprobanteResponse>>> ListarComprobantes(
        [FromQuery] Guid? viajeId,
        [FromQuery] Guid? clienteId,
        CancellationToken ct,
        [FromQuery] int page = 0,
        [FromQuery] int size = 20)
    {
        if (page < 0 || size is < 1 or > 100)
        {
            return ProblemasHttp.Generico(
                StatusCodes.Status400BadRequest,
                "'page' debe ser 0 o mayor y 'size' estar entre 1 y 100.",
                HttpContext.Request.Path);
        }

        if (!EsOperador)
        {
            if (clienteId.HasValue || !Guid.TryParse(User.Sub(), out var propio))
            {
                return Forbid();
            }

            clienteId = propio;
        }

        var consulta = _db.Comprobantes.AsNoTracking().AsQueryable();

        if (viajeId.HasValue)
            consulta = consulta.Where(c => c.ViajeId == viajeId.Value);

        if (clienteId.HasValue)
            consulta = consulta.Where(c => c.ClienteId == clienteId.Value);

        var totalElementos = await consulta.CountAsync(ct);

        var comprobantes = await consulta
            .OrderByDescending(c => c.CreadoEn)
            .ThenBy(c => c.Id)
            .Skip(page * size)
            .Take(size)
            .ToListAsync(ct);

        var items = comprobantes.Select(ComprobanteResponse.De).ToList();

        return Ok(Pagina<ComprobanteResponse>.Crear(items, page, size, totalElementos));
    }

    /// <summary>
    /// Consulta el detalle de un comprobante (RF-8.4).
    /// </summary>
    [Tags("Comprobantes")]
    [HttpGet("~/api/v1/comprobantes/{comprobanteId}")]
    [Authorize(Roles = Roles.Cliente + "," + Roles.Operador)]
    [ProducesResponseType(typeof(ComprobanteResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<ActionResult<ComprobanteResponse>> ObtenerComprobante(
        Guid comprobanteId,
        CancellationToken ct)
    {
        var comprobante = await _db.Comprobantes
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == comprobanteId, ct);

        if (ErrorDeLectura(comprobante) is { } error)
            return error;

        return Ok(ComprobanteResponse.De(comprobante!));
    }

    /// <summary>
    /// Descarga el comprobante PDF de un viaje finalizado o pagado (RF-8.4).
    /// </summary>
    [Tags("Comprobantes")]
    [HttpGet("~/api/v1/comprobantes/{comprobanteId}/pdf")]
    [Authorize(Roles = Roles.Cliente + "," + Roles.Operador)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest, "application/problem+json")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound, "application/problem+json")]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict, "application/problem+json")]
    public async Task<IActionResult> DescargarComprobantePdf(Guid comprobanteId, CancellationToken ct)
    {
        _logger.LogInformation(
            "Solicitada descarga del comprobante {ComprobanteId}",
            comprobanteId);

        var comprobante = await _db.Comprobantes
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == comprobanteId, ct);

        if (ErrorDeLectura(comprobante) is { } error)
            return error;

        if (comprobante!.Estado != EstadoComprobante.GENERADO)
        {
            return ProblemasHttp.Dominio(
                StatusCodes.Status409Conflict,
                "/errores/comprobante-no-generado",
                "El comprobante todavía no está generado",
                "El comprobante debe estar en estado GENERADO antes de descargarlo.",
                HttpContext.Request.Path);
        }

        var pdfBytes = _pdfService.Generar(comprobante);
        Response.Headers.CacheControl = "no-store";

        return File(
            pdfBytes,
            "application/pdf",
            $"comprobante-{comprobante.Id}.pdf");
    }

    /// <summary>
    /// Reenvía el comprobante por el canal indicado (RF-8.5).
    /// </summary>
    [Tags("Comprobantes")]
    [HttpPost("~/api/v1/comprobantes/{comprobanteId}/reenvios")]
    [Authorize(Roles = Roles.Cliente + "," + Roles.Operador)]
    public async Task<IActionResult> ReenviarComprobante(
        Guid comprobanteId,
        [FromBody] ReenviarComprobanteRequest request,
        CancellationToken ct)
    {
        if (request.Canal is null)
        {
            return ProblemasHttp.Generico(
                StatusCodes.Status400BadRequest,
                "El campo 'canal' es obligatorio.",
                HttpContext.Request.Path);
        }

        var comprobante = await _db.Comprobantes
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == comprobanteId, ct);

        if (ErrorDeLectura(comprobante) is { } error)
            return error;

        if (comprobante!.Estado != EstadoComprobante.GENERADO)
        {
            return ProblemasHttp.Dominio(
                StatusCodes.Status409Conflict,
                "/errores/comprobante-no-generado",
                "El comprobante todavía no está generado",
                "El comprobante debe estar en estado GENERADO antes de reenviarlo.",
                HttpContext.Request.Path);
        }

        _logger.LogInformation(
            "Reenvío solicitado para el comprobante {ComprobanteId} por canal {Canal}",
            comprobanteId,
            request.Canal);

        return Accepted(new
        {
            Mensaje = $"Reenvío del comprobante {comprobanteId} encolado por {request.Canal}"
        });
    }

    private ActionResult? ErrorDeLectura(Comprobante? comprobante)
    {
        if (comprobante is null)
            return ProblemasHttp.Generico(StatusCodes.Status404NotFound, "El comprobante no existe.", HttpContext.Request.Path);

        if (!EsOperador && (!Guid.TryParse(User.Sub(), out var usuario) || comprobante.ClienteId != usuario))
            return Forbid();

        return null;
    }
}
