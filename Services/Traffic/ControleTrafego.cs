using System.Net;

namespace CorreiosTracker.Services.Traffic;

/// <summary>
/// Controle de tráfego de uma instância (singleton):
/// - conta os bytes consumidos (corpo comprimido + estimativa de cabeçalhos) e persiste em arquivo;
/// - ao atingir <c>Proxy:LimiteMB</c>, encerra a instância de forma graciosa;
/// - pausa a instância quando a API responde 403/429/407 (possível bloqueio);
/// - opcionalmente espaça as requisições (<c>Proxy:IntervaloMinimoMs</c>).
/// </summary>
public sealed class ControleTrafego : IDisposable
{
    private readonly ILogger<ControleTrafego> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly string? _arquivo;
    private readonly long _limiteBytes;
    private readonly int _overheadBytes;
    private readonly TimeSpan _pausaBloqueio;
    private readonly TimeSpan _intervaloMinimo;
    private readonly SemaphoreSlim _ritmo = new(1, 1);
    private readonly object _arquivoLock = new();

    private readonly bool _rotacaoAtiva;
    private readonly int _maxTrocasSeguidas;
    private readonly TimeSpan _pausaEntreTrocas;

    private long _bytes;
    private long _requisicoes;
    private long _pausadoAteTicks;
    private long _proximoEnvioTicks;
    private int _limiteAvisado;
    private int _bloqueiosSeguidos;
    private int _geracaoIp;
    private int _trocasDeIp;

    public ControleTrafego(
        IConfiguration config,
        ILogger<ControleTrafego> logger,
        IHostApplicationLifetime lifetime)
    {
        _logger          = logger;
        _lifetime        = lifetime;
        _arquivo         = config["Instancia:ArquivoTrafego"];
        _limiteBytes     = config.GetValue<long>("Proxy:LimiteMB", 0) * 1024L * 1024L;
        _overheadBytes   = config.GetValue<int>("Proxy:OverheadBytesPorRequisicao", 1500);
        _pausaBloqueio   = TimeSpan.FromMinutes(config.GetValue<double>("Proxy:PausaBloqueioMinutos", 10));
        _intervaloMinimo = TimeSpan.FromMilliseconds(config.GetValue<int>("Proxy:IntervaloMinimoMs", 0));

        // Troca de IP em caso de bloqueio: só faz sentido com proxy configurado (gateway rotativo).
        _rotacaoAtiva      = config.GetValue<bool>("Proxy:TrocarIpEmBloqueio", true)
                             && !string.IsNullOrWhiteSpace(config["Proxy:Host"]);
        _maxTrocasSeguidas = config.GetValue<int>("Proxy:MaxTrocasIpSeguidas", 5);
        _pausaEntreTrocas  = TimeSpan.FromMilliseconds(config.GetValue<int>("Proxy:PausaEntreTrocasMs", 2000));

        try
        {
            if (!string.IsNullOrWhiteSpace(_arquivo) && File.Exists(_arquivo)
                && long.TryParse(File.ReadAllText(_arquivo).Trim(), out var salvo) && salvo > 0)
            {
                _bytes = salvo;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[TRAFEGO] Não foi possível ler {Arquivo}: {Msg}", _arquivo, ex.Message);
        }

        _logger.LogInformation(
            "[TRAFEGO] Início com {Usado:F1} MB já consumidos | limite: {Limite}",
            BytesTotal / 1048576.0,
            _limiteBytes > 0 ? $"{_limiteBytes / 1048576.0:F0} MB" : "sem limite");
    }

    /// <summary>Muda a cada troca de IP; o <see cref="ProxyRotativoHandler"/> reabre as conexões quando muda.</summary>
    public int GeracaoIp => Volatile.Read(ref _geracaoIp);
    public int TrocasDeIp => Volatile.Read(ref _trocasDeIp);
    public bool RotacaoDeIpAtiva => _rotacaoAtiva;

    /// <summary>Força a próxima requisição a sair por uma conexão nova (IP novo, no gateway rotativo).</summary>
    public void TrocarIp()
    {
        Interlocked.Increment(ref _geracaoIp);
        Interlocked.Increment(ref _trocasDeIp);
    }

    public long BytesTotal => Interlocked.Read(ref _bytes);
    public long LimiteBytes => _limiteBytes;
    public bool Excedeu => _limiteBytes > 0 && BytesTotal >= _limiteBytes;

    public DateTimeOffset? PausadoAte
    {
        get
        {
            var ate = new DateTimeOffset(Interlocked.Read(ref _pausadoAteTicks), TimeSpan.Zero);
            return Interlocked.Read(ref _pausadoAteTicks) > DateTimeOffset.UtcNow.UtcTicks ? ate : null;
        }
    }

    /// <summary>
    /// Deve ser chamado antes de cada requisição à Cainiao. Espera enquanto a instância estiver
    /// pausada por bloqueio, respeita o intervalo mínimo e, se o limite de tráfego foi atingido,
    /// não deixa mais nada sair (o encerramento já foi pedido; o token será cancelado).
    /// </summary>
    public async Task AntesDeRequisicaoAsync(CancellationToken ct)
    {
        if (Excedeu)
            await Task.Delay(Timeout.Infinite, ct);

        while (true)
        {
            var restante = new DateTimeOffset(Interlocked.Read(ref _pausadoAteTicks), TimeSpan.Zero) - DateTimeOffset.UtcNow;
            if (restante <= TimeSpan.Zero) break;
            await Task.Delay(restante, ct);
        }

        if (_intervaloMinimo > TimeSpan.Zero)
        {
            await _ritmo.WaitAsync(ct);
            try
            {
                var espera = new DateTimeOffset(Interlocked.Read(ref _proximoEnvioTicks), TimeSpan.Zero) - DateTimeOffset.UtcNow;
                if (espera > TimeSpan.Zero)
                    await Task.Delay(espera, ct);

                Interlocked.Exchange(ref _proximoEnvioTicks, (DateTimeOffset.UtcNow + _intervaloMinimo).UtcTicks);
            }
            finally
            {
                _ritmo.Release();
            }
        }
    }

    /// <summary>Chamado pelo handler HTTP depois de cada resposta.</summary>
    public void Registrar(HttpStatusCode status, long bytesCorpo, bool respostaHtml = false)
    {
        var total = Interlocked.Add(ref _bytes, bytesCorpo + _overheadBytes);
        var n     = Interlocked.Increment(ref _requisicoes);

        // Bloqueio do site: página HTML anti-robô (status 200) ou 403/429. 407 é o PROXY recusando o login.
        var bloqueio = respostaHtml || status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;
        var motivo   = respostaHtml
            ? "página HTML (verificação anti-robô) no lugar do JSON"
            : $"resposta HTTP {(int)status}";

        if (bloqueio && _rotacaoAtiva)
        {
            var seguidos = Interlocked.Increment(ref _bloqueiosSeguidos);
            if (seguidos <= _maxTrocasSeguidas)
            {
                // Num gateway rotativo, conexão nova = IP novo. Pausa curta e tenta de novo por outro IP.
                TrocarIp();
                DefinirPausa(_pausaEntreTrocas);
                _logger.LogWarning(
                    "[TRAFEGO] ⚠ Cainiao devolveu {Motivo} — trocando o IP do proxy ({N}/{Max} bloqueios seguidos); nova tentativa em {S:F0}s.",
                    motivo, seguidos, _maxTrocasSeguidas, _pausaEntreTrocas.TotalSeconds);
            }
            else
            {
                // Vários IPs seguidos barrados: não é (só) o IP. Para de gastar IPs/dados e espera.
                Interlocked.Exchange(ref _bloqueiosSeguidos, 0);
                PausarLongo($"{motivo}; {_maxTrocasSeguidas} IPs seguidos também foram barrados");
            }
        }
        else if (bloqueio)
        {
            PausarLongo($"{motivo} (sem proxy para trocar de IP)");
        }
        else if (status == HttpStatusCode.ProxyAuthenticationRequired)
        {
            PausarLongo("resposta HTTP 407 (proxy recusou o login/senha)");
        }
        else if (Interlocked.Exchange(ref _bloqueiosSeguidos, 0) > 0)
        {
            _logger.LogInformation(
                "[TRAFEGO] ✔ A Cainiao voltou a responder normalmente depois da troca de IP ({Trocas} troca(s) de IP nesta instância).",
                TrocasDeIp);
        }

        if (n % 20 == 0)
            Salvar();

        if (n % 100 == 0)
        {
            _logger.LogInformation(
                "[TRAFEGO] {Usado:F1} MB consumidos nesta instância{Limite}",
                total / 1048576.0,
                _limiteBytes > 0 ? $" ({total * 100.0 / _limiteBytes:F0}% do limite de {_limiteBytes / 1048576.0:F0} MB)" : "");
        }

        if (_limiteBytes > 0 && total >= _limiteBytes && Interlocked.Exchange(ref _limiteAvisado, 1) == 0)
        {
            Salvar();
            _logger.LogError(
                "[TRAFEGO] 🛑 Limite de {Limite:F0} MB atingido ({Usado:F1} MB) — encerrando a instância.",
                _limiteBytes / 1048576.0, total / 1048576.0);
            _lifetime.StopApplication();
        }
    }

    // A pausa só aumenta: uma pausa curta de troca de IP nunca encurta uma pausa longa já em curso.
    private void DefinirPausa(TimeSpan duracao)
    {
        var novo = (DateTimeOffset.UtcNow + duracao).UtcTicks;
        long atual;
        do
        {
            atual = Interlocked.Read(ref _pausadoAteTicks);
            if (atual >= novo) return;
        }
        while (Interlocked.CompareExchange(ref _pausadoAteTicks, novo, atual) != atual);
    }

    private void PausarLongo(string motivo)
    {
        DefinirPausa(_pausaBloqueio);
        var ate = DateTimeOffset.UtcNow + _pausaBloqueio;
        _logger.LogWarning(
            "[TRAFEGO] ⛔ {Motivo}. Instância pausada por {Min:F0} min (até {Ate:HH:mm:ss}).",
            motivo, _pausaBloqueio.TotalMinutes, ate.ToLocalTime());
    }

    private void Salvar()
    {
        if (string.IsNullOrWhiteSpace(_arquivo)) return;

        lock (_arquivoLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_arquivo);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_arquivo, BytesTotal.ToString());
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[TRAFEGO] Não foi possível gravar {Arquivo}: {Msg}", _arquivo, ex.Message);
            }
        }
    }

    public void Dispose()
    {
        Salvar();
        _ritmo.Dispose();
    }
}
