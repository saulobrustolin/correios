namespace CorreiosTracker.Models;

public enum StatusCodigo
{
    Pendente,
    Processando,
    // Pedido real (a Cainiao conhece o código), mas o vendedor ainda não despachou: não há eventos
    // nem data de postagem. Fica nesse status até aparecerem eventos (então vira VALIDADO/VALIDADO_SEM_CIDADE).
    AguardandoDespacho,
    ValidadoSemCidade,
    Validado,
    Invalido
}

public static class StatusCodigoExtensions
{
    public static string ToDbString(this StatusCodigo status) => status switch
    {
        StatusCodigo.Pendente           => "PENDENTE",
        StatusCodigo.Processando        => "PROCESSANDO",
        StatusCodigo.AguardandoDespacho => "AGUARDANDO_DESPACHO",
        StatusCodigo.ValidadoSemCidade  => "VALIDADO_SEM_CIDADE",
        StatusCodigo.Validado           => "VALIDADO",
        StatusCodigo.Invalido           => "INVALIDO",
        _                               => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static StatusCodigo FromDbString(string value) => value switch
    {
        "PENDENTE"            => StatusCodigo.Pendente,
        "PROCESSANDO"         => StatusCodigo.Processando,
        "AGUARDANDO_DESPACHO" => StatusCodigo.AguardandoDespacho,
        "VALIDADO_SEM_CIDADE" => StatusCodigo.ValidadoSemCidade,
        "VALIDADO"            => StatusCodigo.Validado,
        "INVALIDO"            => StatusCodigo.Invalido,
        _                     => throw new ArgumentOutOfRangeException(nameof(value), value, null)
    };
}
