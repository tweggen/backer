using System.Net;
using Hannibal.Client;
using Hannibal.Client.Configuration;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Tools;

namespace Poe;


/// <summary>
/// Leads to the login page when the Api refuses the user's login, whatever the
/// page was doing.
/// </summary>
internal class FrontendHttpRedirectHandler : DelegatingHandler
{
    private readonly NavigationManager _navigation;
    private readonly AppBasePath _basePath;

    public FrontendHttpRedirectHandler(NavigationManager navigation, AppBasePath basePath)
    {
        _navigation = navigation;
        _basePath = basePath;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);

        /*
         * Only a refused login carries this header. A wrong password on the
         * login page is a 401 as well, but without it.
         */
        if (response.StatusCode == HttpStatusCode.Unauthorized && response.Headers.WwwAuthenticate.Count > 0)
        {
            /*
             * While a page is rendered for the first time, this throws, and the pages
             * catch it. They ask again as soon as they are connected to the browser.
             */
            _navigation.NavigateTo($"{_basePath.Value}/login", forceLoad: true);

            /*
             * The browser is leaving the page. Whatever asked gets no answer any
             * more, or it would show an error for the moment until then.
             */
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return response;
    }
}  
    
    
public static class DependencyInjection
{
    /// <summary>
    /// The factory creates its handlers in scopes of their own, where the page's
    /// NavigationManager is out of reach. So the outermost handler is added here.
    /// </summary>
    private static IServiceCollection _addClientOfPage<TClient, TImplementation>(this IServiceCollection services)
        where TClient : class
        where TImplementation : TClient
    {
        services.AddHttpClient(typeof(TClient).Name).AddHttpMessageHandler<AddTokenHandler>();

        return services.AddScoped<TClient>(serviceProvider =>
        {
            var handler = ActivatorUtilities.CreateInstance<FrontendHttpRedirectHandler>(serviceProvider);
            handler.InnerHandler = serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>()
                .CreateHandler(typeof(TClient).Name);

            var options = serviceProvider.GetRequiredService<IOptions<HannibalServiceClientOptions>>().Value;
            return ActivatorUtilities.CreateInstance<TImplementation>(
                serviceProvider,
                new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri(options.BaseUrl) });
        });
    }


    public static IServiceCollection AddFrontendIdentityApiClient(this IServiceCollection services) =>
        services._addClientOfPage<IIdentityApiService, IdentityApiService>();


    public static IServiceCollection AddFrontendHannibalServiceClient(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        /*
         * Apply the hannibal client options.
         */
        services
            .Configure<HannibalServiceClientOptions>(configuration.GetSection("HannibalServiceClient"));

        return services._addClientOfPage<IHannibalServiceClient, HannibalServiceClient>();
    }
}
