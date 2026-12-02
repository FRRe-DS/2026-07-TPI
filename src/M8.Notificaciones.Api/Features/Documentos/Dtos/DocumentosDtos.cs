using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using M8.Notificaciones.Api.Features.Documentos.Dominio;
using M8.Notificaciones.Api.Features.Documentos.Entities;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;

namespace M8.Notificaciones.Api.Features.Documentos.Dtos;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record GenerarQrRequest( // viajeid en el endpoint
    [property: JsonRequired] Guid ClienteId,
    [Range(30, 3600)] int ValidezSegundos = 600
);

public record QrResponse(
    Guid QrId,
    Guid ViajeId,
    string Estado,
    string Token,
    string ImagenPng,
    DateTime ExpiraEn
);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReenviarComprobanteRequest(
    [property: JsonRequired] Canal? Canal
);

public sealed record ImporteResponse(
    decimal Monto,
    string Moneda
);

/// <summary>Esquema Comprobante del contrato OpenAPI. Los campos opcionales nulos se omiten.</summary>
public sealed record ComprobanteResponse(
    Guid ComprobanteId,
    Guid ViajeId,
    Guid ClienteId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PagoId,
    MotivoComprobante Motivo,
    EstadoComprobante Estado,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImporteResponse? Importe,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EmitidoEn,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UrlPdf,
    DateTimeOffset CreadoEn
)
{
    public static ComprobanteResponse De(Comprobante c) => new(
        ComprobanteId: c.Id,
        ViajeId: c.ViajeId,
        ClienteId: c.ClienteId,
        PagoId: c.PagoId,
        Motivo: c.Motivo,
        Estado: c.Estado,
        Importe: c.MontoTotal.HasValue && !string.IsNullOrWhiteSpace(c.Moneda)
            ? new ImporteResponse(c.MontoTotal.Value, c.Moneda)
            : null,
        EmitidoEn: c.Estado == EstadoComprobante.GENERADO ? c.EmitidoEn : null,
        UrlPdf: c.Estado == EstadoComprobante.GENERADO ? c.UrlPdf : null,
        CreadoEn: c.CreadoEn);
}

//añado el viajeId
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record ValidacionQrNueva(
    [property: JsonRequired] [Required, StringLength(256, MinimumLength = 1)] string Token,
    [property: JsonRequired] Guid ViajeId
);

// respuesta 200
public record ValidacionQr(
    Guid QrId,
    Guid ViajeId,
    DateTime UsadoEn
);

public enum EstadoValidacionQr
{
    Exito,
    NoExiste,
    YaUsado,
    Reemplazado,
    Expirado,
    ViajeNoCoincide
}

public record ResultadoValidacionQr(
    EstadoValidacionQr Estado,
    ValidacionQr? Datos = null
);
