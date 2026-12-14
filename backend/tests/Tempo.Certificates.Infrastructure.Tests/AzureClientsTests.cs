using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tempo.Certificates.Infrastructure.Tests;

public sealed class AzureClientsTests
{
    [Fact]
    public void Sdk_clients_log_nothing_retry_twice_and_use_the_hardened_transport()
    {
        var options = AzureClients.Configure(new TableClientOptions());

        Assert.False(options.Diagnostics.IsLoggingEnabled);
        Assert.False(options.Diagnostics.IsDistributedTracingEnabled);
        Assert.Equal(2, options.Retry.MaxRetries);
        Assert.Equal(TimeSpan.FromSeconds(15), options.Retry.NetworkTimeout);
        Assert.IsType<Azure.Core.Pipeline.HttpClientTransport>(options.Transport);
    }

    [Theory]
    [InlineData("https://sttempo.table.core.windows.net", true)]
    [InlineData("https://sttempo.table.core.windows.net/", true)]
    [InlineData("http://sttempo.table.core.windows.net", false)]
    [InlineData("https://sttempo.blob.core.windows.net", false)]
    [InlineData("https://table.core.windows.net.example.com", false)]
    [InlineData("not a url", false)]
    public void Only_an_azure_https_table_endpoint_is_accepted(string endpoint, bool accepted)
    {
        var create = () => AzureClients.TableStore(endpoint, new NoCredential(), NullLogger.Instance);

        if (accepted)
        {
            Assert.NotNull(create());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(create);
        }
    }

    [Theory]
    [InlineData("https://kv-tempo.vault.azure.net/", true)]
    [InlineData("http://kv-tempo.vault.azure.net/", false)]
    [InlineData("https://kv-tempo.example.com/", false)]
    public void Only_an_azure_https_key_vault_is_accepted(string url, bool accepted)
    {
        var create = () => AzureClients.SecretSource(url, new NoCredential());

        if (accepted)
        {
            Assert.NotNull(create());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(create);
        }
    }

    [Fact]
    public void Operator_table_clients_name_their_tables_and_check_the_endpoint()
    {
        Assert.Equal("DeviceRegistry", AzureClients.Registry("https://sttempo.table.core.windows.net", new NoCredential()).Name);
        Assert.Equal("DeviceState", AzureClients.State("https://sttempo.table.core.windows.net", new NoCredential()).Name);
        Assert.Throws<InvalidOperationException>(() => AzureClients.Registry("https://sttempo.blob.core.windows.net", new NoCredential()));
    }

    private sealed class NoCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
