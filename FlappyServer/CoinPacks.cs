namespace FlappyServer;

internal static class CoinPacks
{
    internal sealed record Pack(string Id, string Name, int Coins, decimal PriceUsd)
    {
        public string AmountKey => Id + "Coins";
        public string PriceKey => Id + "Usd";
        public string SaleKey => Id + "SaleUsd";
    }

    public static readonly Pack[] Catalog = [
        new("coin-pocket", "Coin Pocket", 500, .99m),
        new("coin-pouch", "Coin Pouch", 1200, 1.99m),
        new("coin-chest", "Coin Chest", 3500, 4.99m)
    ];

    public const string EnabledKey = "coinStoreEnabled";
    public static readonly StoreRewards.Field[] Fields = [
        new(EnabledKey, "Enable Coin Store", "Availability", 1, 1, 1),
        .. Catalog.SelectMany(pack => new StoreRewards.Field[] {
            new(pack.AmountKey, "Coins per pack", pack.Name, pack.Coins, 1, int.MaxValue, 1),
            new(pack.PriceKey, "Price (USD)", pack.Name, pack.PriceUsd, .01m, 999999.99m, .01m),
            new(pack.SaleKey, "Sale price (USD, optional)", pack.Name, 0, .01m, 999999.99m, .01m, Optional: true)
        })
    ];
}
