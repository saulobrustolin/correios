namespace CorreiosTracker.Models;

public class EstadoGerador
{
    public int PrefixoAtual { get; set; }
    public int UltimoNumeroGerado { get; set; }
    // Lido do banco a cada execução — altere direto no PostgreSQL para mudar o prefixo de letras
    public string PrefixoLetras { get; set; } = "NN";
}
