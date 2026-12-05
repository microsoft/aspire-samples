using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace MetricsApp.Checkout;

/// <summary>
/// Keeps carts in memory and expires carts that haven't changed for <see cref="IdleTimeout"/>, so carts that shoppers
/// leave open don't pile up. A real checkout service would use a distributed cache or database with expiry.
/// </summary>
public sealed class CartStore : IDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan s_expiryInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, Cart> _carts = new();
    private readonly CheckoutTelemetry _telemetry;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CartStore> _logger;
    private readonly ITimer _expiryTimer;

    public CartStore(CheckoutTelemetry telemetry, TimeProvider timeProvider, ILogger<CartStore> logger)
    {
        _telemetry = telemetry;
        _timeProvider = timeProvider;
        _logger = logger;
        _expiryTimer = timeProvider.CreateTimer(_ => RemoveIdleCarts(), null, s_expiryInterval, s_expiryInterval);
    }

    public int Count => _carts.Count;

    public Cart Create()
    {
        var cart = new Cart(Guid.NewGuid(), _timeProvider.GetUtcNow());
        _carts[cart.Id] = cart;
        _telemetry.CartOpened();
        return cart;
    }

    public bool TryGet(Guid cartId, [NotNullWhen(true)] out Cart? cart) => _carts.TryGetValue(cartId, out cart);

    public bool Remove(Guid cartId)
    {
        if (!_carts.TryRemove(cartId, out _))
        {
            return false;
        }

        _telemetry.CartClosed();
        return true;
    }

    private void RemoveIdleCarts()
    {
        var idleSince = _timeProvider.GetUtcNow() - IdleTimeout;
        foreach (var (cartId, cart) in _carts)
        {
            // Remove() also decrements checkout.carts.active, so the metric drops when a cart expires
            if (cart.TryLockIfIdle(idleSince) && Remove(cartId))
            {
                _logger.CartExpired(cartId, cart.ToDto().ItemCount, cart.UpdatedAt);
            }
        }
    }

    public void Dispose() => _expiryTimer.Dispose();
}

public sealed class Cart(Guid id, DateTimeOffset createdAt)
{
    private readonly Lock _lock = new();
    private readonly List<(Product Product, int Quantity)> _lines = [];
    private bool _locked;

    public Guid Id { get; } = id;

    public DateTimeOffset UpdatedAt { get; private set; } = createdAt;

    /// <summary>
    /// Locks the cart while it's checked out or abandoned, so a concurrent checkout, change, or abandon is rejected
    /// instead of placing a second order or changing an order that's already being paid for.
    /// </summary>
    public bool TryLock()
    {
        lock (_lock)
        {
            if (_locked)
            {
                return false;
            }

            _locked = true;
            return true;
        }
    }

    public void Unlock()
    {
        lock (_lock)
        {
            _locked = false;
        }
    }

    /// <summary>Locks the cart for expiry if it hasn't changed since <paramref name="idleSince"/> and isn't locked already.</summary>
    public bool TryLockIfIdle(DateTimeOffset idleSince)
    {
        lock (_lock)
        {
            if (_locked || UpdatedAt >= idleSince)
            {
                return false;
            }

            _locked = true;
            return true;
        }
    }

    /// <summary>Sets the quantity of a product and returns the change in units, or null when the cart is locked.</summary>
    public int? SetQuantity(Product product, int quantity, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_locked)
            {
                return null;
            }

            var index = _lines.FindIndex(l => l.Product.Sku == product.Sku);
            var previous = index >= 0 ? _lines[index].Quantity : 0;

            if (quantity == 0 && index >= 0)
            {
                _lines.RemoveAt(index);
            }
            else if (index >= 0)
            {
                _lines[index] = (product, quantity);
            }
            else if (quantity > 0)
            {
                _lines.Add((product, quantity));
            }

            UpdatedAt = now;
            return quantity - previous;
        }
    }

    public IReadOnlyList<CartLine> GetLines()
    {
        lock (_lock)
        {
            return [.. _lines.Select(l => new CartLine(l.Product.Sku, l.Product.Name, l.Product.Price, l.Quantity, l.Product.Price * l.Quantity))];
        }
    }

    public CartDto ToDto()
    {
        var lines = GetLines();
        return new CartDto(Id, lines, lines.Sum(l => l.Quantity), lines.Sum(l => l.LineTotal), UpdatedAt);
    }
}
