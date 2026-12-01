using System;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;

namespace BTCPayServer.Plugins.Payjoin.Services;

public class PayjoinPluginDbContextFactory(IOptions<DatabaseOptions> options) : BaseDbContextFactory<PayjoinPluginDbContext>(options, "BTCPayServer.Plugins.Payjoin")
{
    public override PayjoinPluginDbContext CreateContext(Action<NpgsqlDbContextOptionsBuilder>? npgsqlOptionsAction = null)
    {
        var builder = new DbContextOptionsBuilder<PayjoinPluginDbContext>();
        ConfigureBuilder(builder, npgsqlOptionsAction);
        return new PayjoinPluginDbContext(builder.Options);
    }
}
