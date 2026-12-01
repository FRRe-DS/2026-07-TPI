using M8.Notificaciones.Api.Features.Documentos.Dominio;

namespace M8.Notificaciones.Api.Features.Documentos.Entities;

public class Comprobante
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EventoId { get; set; }
    public Guid ViajeId { get; set; }
    public Guid? PagoId { get; set; }
    public Guid ClienteId { get; set; }
    public MotivoComprobante Motivo { get; set; }
    public EstadoComprobante Estado { get; set; } = EstadoComprobante.PENDIENTE;
    public decimal? MontoTotal { get; set; }
    public string? Moneda { get; set; }
    public DateTimeOffset CreadoEn { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EmitidoEn { get; set; }
    public string? UrlPdf { get; set; }
    public int Version { get; set; }
}
