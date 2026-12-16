using CorreiosTracker.Repositories;
using CorreiosTracker.Schedulers;
using CorreiosTracker.Services.CityResolver;
using System.Net;
using CorreiosTracker.Services.Cainiao;
using CorreiosTracker.Services.Despacho;
using CorreiosTracker.Services.Generator;
using CorreiosTracker.Services.Traffic;
using CorreiosTracker.Services.Validator;
using CorreiosTracker.Workers;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Banco de dados
// ---------------------------------------------------------------------------
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Connection string 'Default' não configurada.");

var dataSource = NpgsqlDataSource.Create(connectionString);
builder.Services.AddSingleton(dataSource);
builder.Services.AddSingleton<ICodigoRepository, CodigoRepository>();

// ---------------------------------------------------------------------------
// HttpClient para a API Cainiao
// ---------------------------------------------------------------------------
// Controle de tráfego: conta bytes, aplica limite, pausa em bloqueio (403/429/407).
builder.Services.AddSingleton<ControleTrafego>();
builder.Services.AddTransient<TrafegoHandler>();

builder.Services.AddHttpClient("cainiao", client =>
    {
        client.BaseAddress = new Uri("https://global.cainiao.com");
        client.DefaultRequestHeaders.Add(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
        client.Timeout = TimeSpan.FromSeconds(30);
    })
    .ConfigurePrimaryHttpMessageHandler(sp => new ProxyRotativoHandler(
        () => CriarHandlerCainiao(builder.Configuration),
        sp.GetRequiredService<ControleTrafego>()))
    .AddHttpMessageHandler<TrafegoHandler>();

// ---------------------------------------------------------------------------
// Serviços de negócio (Transient: cada job execution cria instâncias frescas)
// ---------------------------------------------------------------------------
builder.Services.AddTransient<IGeradorService, GeradorService>();
builder.Services.AddTransient<IValidadorService, ValidadorService>();
builder.Services.AddTransient<ICidadeResolverService, CidadeResolverService>();

// Status AGUARDANDO_DESPACHO: validador de despacho + cidade do despacho (serviços e jobs separados)
builder.Services.AddTransient<CainiaoClient>();
builder.Services.AddTransient<IDespachoValidadorService, DespachoValidadorService>();
builder.Services.AddTransient<IDespachoCidadeService, DespachoCidadeService>();

// ---------------------------------------------------------------------------
// Jobs Quartz (registrados para injeção de dependência via IServiceScopeFactory)
// ---------------------------------------------------------------------------
builder.Services.AddTransient<GeradorJob>();
builder.Services.AddTransient<ValidadorJob>();
builder.Services.AddTransient<CidadeResolverJob>();
builder.Services.AddTransient<DespachoValidadorJob>();
builder.Services.AddTransient<DespachoCidadeJob>();

// ---------------------------------------------------------------------------
// Agendamento
// ---------------------------------------------------------------------------
QuartzConfigurator.Configure(builder.Services, builder.Configuration);

// ---------------------------------------------------------------------------
// API
// ---------------------------------------------------------------------------
builder.Services.AddControllers();

// Permite parar esta instância de fora (scripts/instancias.ps1) criando um arquivo.
builder.Services.AddHostedService<ParadaPorArquivoService>();

var app = builder.Build();

{
    var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Instancia");
    var proxyHost = builder.Configuration["Proxy:Host"];
    log.LogInformation(
        "[INSTANCIA] Nome: {Nome} | proxy: {Proxy} | gerador: {Gerador} | urls: {Urls}",
        builder.Configuration["Instancia:Nome"] ?? "(sem nome)",
        string.IsNullOrWhiteSpace(proxyHost)
            ? "NENHUM (IP direto)"
            : $"{proxyHost}:{builder.Configuration.GetValue<int>("Proxy:Porta", 823)}",
        builder.Configuration.GetValue<bool>("Gerador:Habilitado", true) ? "habilitado" : "desabilitado",
        builder.Configuration["urls"] ?? "(padrão)");
}

app.MapControllers();

app.Run();

// ---------------------------------------------------------------------------
// Handler HTTP do cliente "cainiao": proxy opcional (configurado por instância).
// A descompressão gzip é feita pelo TrafegoHandler, para contar os bytes reais.
// ---------------------------------------------------------------------------
static SocketsHttpHandler CriarHandlerCainiao(IConfiguration config)
{
    var handler = new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None
    };

    var host = config["Proxy:Host"];
    if (string.IsNullOrWhiteSpace(host))
        return handler;

    var porta = config.GetValue<int>("Proxy:Porta", 823);
    var proxy = new WebProxy(new Uri($"http://{host}:{porta}"));

    var usuario = config["Proxy:Usuario"];
    var senha   = config["Proxy:Senha"];
    if (!string.IsNullOrEmpty(usuario))
        proxy.Credentials = new NetworkCredential(usuario, senha);

    handler.Proxy    = proxy;
    handler.UseProxy = true;

    // Em gateway rotativo, cada conexão nova sai por um IP diferente. Conexões reaproveitadas
    // mantêm o mesmo IP; este tempo define de quanto em quanto tempo o IP de saída pode trocar.
    handler.PooledConnectionLifetime =
        TimeSpan.FromSeconds(config.GetValue<int>("Proxy:VidaConexaoSegundos", 30));

    return handler;
}
