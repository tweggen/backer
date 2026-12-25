using Hannibal.Client;
using Hannibal.Client.Configuration;
using Microsoft.Extensions.Options;
using Tools;

namespace BackerAgent;

public static class DependencyInjection
{

    public static IServiceCollection AddBackgroundHannibalServiceClient(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        /*
         * Apply the hannibal client options.
         */
        services
            .Configure<HannibalServiceClientOptions>(configuration.GetSection("HannibalServiceClient"));
        
        
        services.AddSingleton<AgentLogin>();

        // Combine the HTTP client registration with the service registration
        services
            .AddHttpClient<IHannibalServiceClient, HannibalServiceClient>((serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<HannibalServiceClientOptions>>().Value;
                client.BaseAddress = new Uri(options.BaseUrl);
            })
            .AddHttpMessageHandler(sp0 =>
            {
                return new Tools.AutoAuthHandler(
                    sp0,
                    sp0.GetRequiredService<IStaticTokenProvider>(),
                    (sp, cancellationToken) =>
                        sp.GetRequiredService<AgentLogin>().LoginAsync(cancellationToken),
                    sp0.GetRequiredService<ILogger<Tools.AutoAuthHandler>>());
            });

        return services;
    }
}
