using Polly;

namespace MetricsApp.Client.Services;

/// <summary>The shopper's cart and checkout state. Kept for the app's lifetime so it survives signing in.</summary>
public sealed class ShopSession(CheckoutClient client)
{
    public const int MaxQuantity = 10;

    // Cart changes and checkout run one at a time, so fast clicks can't create a second cart or apply a stale quantity
    private readonly SemaphoreSlim _cartLock = new(1, 1);

    public List<Product>? Products { get; private set; }

    public Cart? Cart { get; private set; }

    public OrderConfirmation? LastOrder { get; private set; }

    public string PaymentMethod { get; set; } = "card";

    public string ShippingMethod { get; set; } = "standard";

    public string? Error { get; private set; }

    public bool IsPlacingOrder { get; private set; }

    public int ItemCount => Cart?.ItemCount ?? 0;

    public event Action? Changed;

    public async Task LoadProductsAsync()
    {
        try
        {
            Products ??= await client.GetProductsAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or ExecutionRejectedException)
        {
            Error = $"Couldn't load the catalog: {ex.Message}";
        }
    }

    public int QuantityOf(string sku) => Cart?.Items.FirstOrDefault(i => i.Sku == sku)?.Quantity ?? 0;

    public Task AddAsync(Product product) => ChangeQuantityAsync(product.Sku, 1);

    /// <summary>Changes a product's quantity by <paramref name="delta"/> units, starting from the cart's latest quantity.</summary>
    public async Task ChangeQuantityAsync(string sku, int delta)
    {
        await _cartLock.WaitAsync();
        try
        {
            var current = QuantityOf(sku);
            var quantity = Math.Clamp(current + delta, 0, MaxQuantity);
            if (quantity == current)
            {
                return;
            }

            Error = null;
            LastOrder = null;

            Cart ??= await client.CreateCartAsync();

            // The cart is gone if the service restarted; start a new one
            var updated = await client.SetQuantityAsync(Cart.Id, sku, quantity);
            if (updated is null)
            {
                Cart = await client.CreateCartAsync();
                updated = await client.SetQuantityAsync(Cart.Id, sku, quantity);
            }

            Cart = updated;
        }
        catch (Exception ex) when (ex is HttpRequestException or ExecutionRejectedException)
        {
            Error = $"Couldn't update the cart: {ex.Message}";
        }
        finally
        {
            _cartLock.Release();
        }

        Changed?.Invoke();
    }

    public async Task PlaceOrderAsync()
    {
        IsPlacingOrder = true;
        Error = null;
        Changed?.Invoke();

        // Waits for pending cart changes, so the order includes them
        await _cartLock.WaitAsync();
        try
        {
            if (Cart is not { ItemCount: > 0 } cart)
            {
                return;
            }

            var (order, error) = await client.CheckoutAsync(cart.Id, PaymentMethod, ShippingMethod);
            if (order is not null)
            {
                LastOrder = order;
                Cart = null;
            }
            else
            {
                Error = error;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or ExecutionRejectedException)
        {
            Error = $"Checkout failed: {ex.Message}";
        }
        finally
        {
            _cartLock.Release();
            IsPlacingOrder = false;
            Changed?.Invoke();
        }
    }

    public void StartNewOrder()
    {
        LastOrder = null;
        Changed?.Invoke();
    }
}
