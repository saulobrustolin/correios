namespace CorreiosTracker.Services.Traffic;

/// <summary>
/// Handler primário do HttpClient "cainiao" que permite TROCAR O IP DE SAÍDA sob demanda.
/// Num gateway rotativo (ex.: DataImpulse), cada conexão nova ao proxy sai por um IP diferente, mas as
/// conexões já abertas são reaproveitadas (mesmo IP). Quando <see cref="ControleTrafego.GeracaoIp"/> muda,
/// este handler passa a usar um <see cref="SocketsHttpHandler"/> novo — pool novo, conexões novas, IP novo —
/// e descarta o antigo depois que as requisições em andamento terminarem.
/// </summary>
public sealed class ProxyRotativoHandler : HttpMessageHandler
{
    private static readonly TimeSpan AtrasoParaDescartar = TimeSpan.FromSeconds(60);

    private readonly Func<SocketsHttpHandler> _criar;
    private readonly ControleTrafego _controle;
    private readonly object _lock = new();

    private HttpMessageInvoker? _atual;
    private int _geracao = -1;

    public ProxyRotativoHandler(Func<SocketsHttpHandler> criar, ControleTrafego controle)
    {
        _criar    = criar;
        _controle = controle;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        => ObterInvoker().SendAsync(request, ct);

    private HttpMessageInvoker ObterInvoker()
    {
        lock (_lock)
        {
            var geracaoAtual = _controle.GeracaoIp;
            if (_atual is null || geracaoAtual != _geracao)
            {
                var antigo = _atual;
                _atual   = new HttpMessageInvoker(_criar(), disposeHandler: true);
                _geracao = geracaoAtual;

                if (antigo is not null)
                    _ = DescartarDepoisAsync(antigo);
            }

            return _atual;
        }
    }

    private static async Task DescartarDepoisAsync(HttpMessageInvoker invoker)
    {
        try
        {
            await Task.Delay(AtrasoParaDescartar);
        }
        finally
        {
            invoker.Dispose();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_lock)
            {
                _atual?.Dispose();
                _atual = null;
            }
        }

        base.Dispose(disposing);
    }
}
