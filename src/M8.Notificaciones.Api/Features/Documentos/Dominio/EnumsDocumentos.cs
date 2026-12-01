using System.Text.Json.Serialization;
using M8.Notificaciones.Api.Features.Notificaciones.Dominio;

namespace M8.Notificaciones.Api.Features.Documentos.Dominio;

/// <summary>Evento o motivo que originó el comprobante (esquema Comprobante.motivo).</summary>
[JsonConverter(typeof(EnumContrato<MotivoComprobante>))]
public enum MotivoComprobante
{
    FINALIZACION_VIAJE,
    PAGO,
    REINTEGRO
}

/// <summary>Estado de generación del PDF (esquema Comprobante.estado).</summary>
[JsonConverter(typeof(EnumContrato<EstadoComprobante>))]
public enum EstadoComprobante
{
    PENDIENTE,
    GENERADO,
    ERROR
}
