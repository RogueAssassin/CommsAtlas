// CommsAtlas only ever READS from UniFi. This handler sits under every connection to UniFi and refuses anything that is not a read before it
// leaves the server, so no change to the code, now or later, can create, change or delete anything in UniFi.
using System.Net;

sealed class ReadOnlyHandler : DelegatingHandler
{
    public ReadOnlyHandler(HttpMessageHandler inner) : base(inner) { }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            throw new ConnectorException("CommsAtlas only reads from UniFi: a " + request.Method + " request was refused before it was sent.");
        return base.SendAsync(request, ct);
    }

    /** Redirects are not followed: the API key header would go along to wherever a redirect points. */
    public static HttpClient Client(bool acceptSelfSigned, bool followRedirects = false)
    {
        var inner = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = followRedirects, MaxAutomaticRedirections = 5 };
        if (acceptSelfSigned) inner.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return new HttpClient(new ReadOnlyHandler(inner)) { Timeout = TimeSpan.FromSeconds(30) };
    }
}
