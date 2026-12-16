namespace CorreiosTracker.Models;

public record CodigoUpdate(
    int Id,
    StatusCodigo Status,
    DateOnly? Postagem = null,
    string? Destino = null
);
