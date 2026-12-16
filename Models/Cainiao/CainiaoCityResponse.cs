using System.Text.Json.Serialization;

namespace CorreiosTracker.Models.Cainiao;

// Resposta de /global/getCity.json?mailNo=XXX
// Exemplo: {"module":"Rio+de+Janeiro","success":true}
// "module" vem URL-encoded ('+' = espaço). Quando a Cainiao ainda não sabe a cidade
// (ou quando mais de um código é enviado), devolve o texto genérico "Destino".
public class CainiaoCityResponse
{
    [JsonPropertyName("module")]
    public string? Module { get; set; }

    [JsonPropertyName("success")]
    public bool Success { get; set; }
}
