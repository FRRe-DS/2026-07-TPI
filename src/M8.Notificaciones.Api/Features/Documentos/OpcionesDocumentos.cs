namespace M8.Notificaciones.Api.Features.Documentos;

/// <summary>Sección "Documentos" de la configuración.</summary>
public sealed class OpcionesDocumentos
{
    public const string Seccion = "Documentos";

    public OpcionesGeneracionComprobantes Generacion { get; set; } = new();
}

/// <summary>Política de generación asíncrona de comprobantes PDF en segundo plano (RNF-13).</summary>
public sealed class OpcionesGeneracionComprobantes
{
    /// <summary>Si es false, el worker en segundo plano no arranca (los tests lo controlan a mano).</summary>
    public bool Habilitado { get; set; } = true;

    public int MaxIntentos { get; set; } = 3;
    public int IntervaloSondeoMs { get; set; } = 1000;
    public int TamanoLote { get; set; } = 20;
}
