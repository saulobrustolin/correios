using System.Diagnostics;
using System.Net.Http.Json;
using CorreiosTracker.Models.Cainiao;
using CorreiosTracker.Repositories;
using CorreiosTracker.Services.Traffic;
using Microsoft.AspNetCore.Mvc;

namespace CorreiosTracker.Controllers;

[ApiController]
[Route("status")]
public class StatusController : ControllerBase
{
    private readonly ICodigoRepository _repo;
    private readonly ControleTrafego _trafego;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpFactory;

    public StatusController(
        ICodigoRepository repo,
        ControleTrafego trafego,
        IConfiguration config,
        IHttpClientFactory httpFactory)
    {
        _repo        = repo;
        _trafego     = trafego;
        _config      = config;
        _httpFactory = httpFactory;
    }

    /// <summary>
    /// Situação desta instância e, se <paramref name="contagem"/> for true, a contagem de códigos
    /// por status (consulta o banco; em tabelas grandes pode levar alguns segundos).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] bool contagem = true, CancellationToken ct = default)
    {
        var porStatus = contagem ? await _repo.ContarPorStatusAsync(ct) : null;

        return Ok(new
        {
            instancia  = _config["Instancia:Nome"] ?? "(sem nome)",
            pid        = Environment.ProcessId,
            iniciadaEm = Process.GetCurrentProcess().StartTime,
            gerador    = _config.GetValue<bool>("Gerador:Habilitado", true),
            proxy      = string.IsNullOrWhiteSpace(_config["Proxy:Host"])
                            ? "(sem proxy — IP direto)"
                            : $"{_config["Proxy:Host"]}:{_config.GetValue<int>("Proxy:Porta", 823)}",
            trafego = new
            {
                usadoMB    = Math.Round(_trafego.BytesTotal / 1048576.0, 2),
                limiteMB   = _trafego.LimiteBytes > 0 ? Math.Round(_trafego.LimiteBytes / 1048576.0) : (double?)null,
                pausadoAte = _trafego.PausadoAte,
                trocasDeIp = _trafego.TrocasDeIp,
                trocaDeIpEmBloqueio = _trafego.RotacaoDeIpAtiva
            },
            codigosPorStatus = porStatus
        });
    }

    /// <summary>
    /// Troca o IP de saída agora: a próxima requisição abre conexões novas no gateway do proxy.
    /// Só muda de IP com um gateway rotativo (ex.: DataImpulse).
    /// </summary>
    [HttpPost("trocar-ip")]
    public IActionResult TrocarIp()
    {
        _trafego.TrocarIp();
        return Ok(new { ok = true, trocasDeIp = _trafego.TrocasDeIp });
    }

    /// <summary>
    /// Teste do proxy: mostra o IP de saída e consulta uma cidade na Cainiao.
    /// Consome ~2 KB e passa pelo mesmo HttpClient dos jobs.
    /// </summary>
    [HttpGet("proxy")]
    public async Task<IActionResult> TestarProxy(CancellationToken ct)
    {
        var http = _httpFactory.CreateClient("cainiao");
        var sw   = Stopwatch.StartNew();

        try
        {
            var ip     = (await http.GetStringAsync("https://api.ipify.org", ct)).Trim();
            var cidade = await http.GetStringAsync(
                "/global/getCity.json?mailNo=NN475856985BR&lang=pt-BR&language=pt-BR", ct);

            // Mesmo caminho do validador (gzip + JSON), com 3 códigos de exemplo; não toca no banco.
            var detalhe = await http.GetFromJsonAsync<CainiaoResponse>(
                "/global/detail.json?mailNos=NN476486243BR,NN476486257BR,NN476486265BR", ct);

            return Ok(new
            {
                ok = true,
                ipDeSaida = ip,
                getCity = cidade,
                detailJsonModulos = detalhe?.Module?.Count ?? 0,
                ms = sw.ElapsedMilliseconds
            });
        }
        catch (Exception ex)
        {
            return StatusCode(502, new { ok = false, erro = ex.Message, ms = sw.ElapsedMilliseconds });
        }
    }
}
