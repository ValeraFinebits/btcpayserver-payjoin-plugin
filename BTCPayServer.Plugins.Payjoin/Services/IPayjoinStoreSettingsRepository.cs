using System.Collections.Generic;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Payjoin.Models;

namespace BTCPayServer.Plugins.Payjoin.Services;

public interface IPayjoinStoreSettingsRepository
{
    Task<PayjoinStoreSettings?> GetAsync(string storeId);
    Task<IReadOnlyList<(string StoreId, PayjoinStoreSettings Settings)>> GetAllAsync();
    Task SetAsync(string storeId, PayjoinStoreSettings settings);
}
