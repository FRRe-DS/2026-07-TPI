using Microsoft.EntityFrameworkCore;
using M8.Notificaciones.Api.Features.Documentos.Entities;

namespace M8.Notificaciones.Api.Features.Documentos;

/// <summary>
/// Configuración EF Core de las tablas de Documentos (patrón de NotificacionesModelo y ViajesModelo).
/// </summary>
public static class DocumentosModelo
{
    public static void Configurar(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Comprobante>(entity =>
        {
            entity.ToTable("Comprobantes");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.EventoId).IsRequired();
            entity.Property(c => c.ViajeId).IsRequired();
            entity.Property(c => c.ClienteId).IsRequired();
            entity.Property(c => c.Motivo).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(c => c.Estado).HasConversion<string>().HasMaxLength(20).IsRequired();
            entity.Property(c => c.MontoTotal).HasPrecision(18, 2);
            entity.Property(c => c.Moneda).HasMaxLength(3);
            entity.Property(c => c.UrlPdf).HasMaxLength(256);

            // Concurrencia optimista: UPDATE ... WHERE "Version" = @original.
            entity.Property(c => c.Version).IsConcurrencyToken();

            // Idempotencia a nivel base: un mismo evento no puede generar dos comprobantes.
            entity.HasIndex(c => c.EventoId).IsUnique();

            // Índices para consultas, filtros y worker de generación.
            entity.HasIndex(c => c.ViajeId);
            entity.HasIndex(c => c.ClienteId);
            entity.HasIndex(c => c.CreadoEn);
            entity.HasIndex(c => c.Estado);
        });
    }
}
