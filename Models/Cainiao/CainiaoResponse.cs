using System.Text.Json;
using System.Text.Json.Serialization;

namespace CorreiosTracker.Models.Cainiao;

// O JSON retornado é { "module": [...] } — sem "data" aninhado.
public class CainiaoResponse
{
    [JsonPropertyName("module")]
    public List<CainiaoModule>? Module { get; set; }
}

public class CainiaoModule
{
    [JsonPropertyName("mailNo")]
    public string MailNo { get; set; } = string.Empty;

    // Ex.: "SELLER_PREPARING" (pedido criado, vendedor ainda não despachou).
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("statusDesc")]
    public string? StatusDesc { get; set; }

    [JsonPropertyName("detailList")]
    public List<CainiaoDetail>? DetailList { get; set; }

    /// <summary>
    /// Pedido existente, ainda sem eventos: "Awaiting seller dispatch" / SELLER_PREPARING.
    /// (Um código desconhecido vem como "Abnormal status".)
    /// </summary>
    [JsonIgnore]
    public bool AguardandoDespacho =>
        string.Equals(Status, "SELLER_PREPARING", StringComparison.OrdinalIgnoreCase)
        || (StatusDesc?.Contains("Awaiting seller dispatch", StringComparison.OrdinalIgnoreCase) ?? false);
}

public class CainiaoDetail
{
    // A Cainiao retorna "time" tanto como string ("2025-01-15 10:30:00")
    // quanto como número (Unix timestamp em ms: 1736000000000).
    // JsonElement aceita qualquer tipo e deixamos o parsing para o serviço.
    [JsonPropertyName("time")]
    public JsonElement Time { get; set; }

    // Typo intencional: a API Cainiao retorna "standerdDesc" (não "standardDesc").
    [JsonPropertyName("standerdDesc")]
    public string? StanderdDesc { get; set; }
}

public static class CainiaoDetailExtensions
{
    /// <summary>Data de postagem: o último item de detailList é o evento mais antigo.</summary>
    public static DateOnly? PostagemDate(this CainiaoModule modulo)
        => modulo.DetailList is { Count: > 0 } lista ? lista[^1].ParseTime() : null;

    public static DateOnly? ParseTime(this CainiaoDetail detail)
    {
        return detail.Time.ValueKind switch
        {
            JsonValueKind.Number => DateOnly.FromDateTime(
                DateTimeOffset.FromUnixTimeMilliseconds(detail.Time.GetInt64()).UtcDateTime),

            JsonValueKind.String => DateTime.TryParse(detail.Time.GetString(), out var dt)
                ? DateOnly.FromDateTime(dt)
                : null,

            _ => null
        };
    }
}
