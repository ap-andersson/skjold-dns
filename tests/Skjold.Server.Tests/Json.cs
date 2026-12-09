using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skjold.Server.Tests;

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static Task<T?> Read<T>(this HttpResponseMessage response) =>
        response.Content.ReadFromJsonAsync<T>(Options, TestContext.Current.CancellationToken);

    public static Task<HttpResponseMessage> PostJson<T>(this HttpClient client, string url, T body) =>
        client.PostAsJsonAsync(url, body, Options, TestContext.Current.CancellationToken);

    public static Task<HttpResponseMessage> PutJson<T>(this HttpClient client, string url, T body) =>
        client.PutAsJsonAsync(url, body, Options, TestContext.Current.CancellationToken);

    public static Task<T?> GetJson<T>(this HttpClient client, string url) =>
        client.GetFromJsonAsync<T>(url, Options, TestContext.Current.CancellationToken);
}
