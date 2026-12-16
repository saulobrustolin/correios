using CorreiosTracker.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace CorreiosTracker.Controllers;

[ApiController]
[Route("codigos")]
public class CodigosController : ControllerBase
{
    private readonly ICodigoRepository _repo;

    public CodigosController(ICodigoRepository repo) => _repo = repo;

    /// <summary>
    /// Retorna códigos VALIDADOS (com data de postagem e cidade definidas).
    /// </summary>
    /// <param name="data">Data de postagem no formato YYYY-MM-DD (obrigatório).</param>
    /// <param name="cidade">Filtro opcional pelo nome da cidade (case-insensitive, correspondência exata).</param>
    [HttpGet]
    public async Task<IActionResult> GetValidados(
        [FromQuery] string data,
        [FromQuery] string? cidade,
        CancellationToken ct)
    {
        if (!DateOnly.TryParse(data, out var dataParsed))
            return BadRequest(new { erro = "Parâmetro 'data' inválido. Use o formato YYYY-MM-DD." });

        var codigos = await _repo.QueryValidadosAsync(dataParsed, cidade, ct);

        var resultado = codigos.Select(c => new
        {
            codigo   = c.CodigoPostal,
            postagem = c.Postagem!.Value.ToString("yyyy-MM-dd"),
            destino  = c.Destino
        });

        return Ok(resultado);
    }
}
