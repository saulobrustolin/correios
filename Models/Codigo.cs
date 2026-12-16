namespace CorreiosTracker.Models;

public class Codigo
{
    public int Id { get; set; }
    public string CodigoPostal { get; set; } = string.Empty;
    public string? Destino { get; set; }
    public DateOnly? Postagem { get; set; }
    public StatusCodigo Status { get; set; }
    public int TentativasValidacao { get; set; }
    public DateTime CriadoEm { get; set; }
}
