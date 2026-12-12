using Plaza.Orders;
using Plaza.Orders.Domain;
using Xunit;

namespace Plaza.UnitTests;

public sealed class PlaceOrderValidationTests
{
    private const string Key = "0193b6f0-6d2c-7cc1-9f3e-2b8a1d4c5e6f";

    private static PlaceOrderRequest Valid() =>
        new(Guid.NewGuid(), "tok_test_ok", [new PlaceOrderLine(Guid.NewGuid(), 1)]);

    private static Dictionary<string, string[]> Validate(PlaceOrderRequest request, string? idempotencyKey = Key) =>
        OrderEndpoints.Validate(request, idempotencyKey);

    [Fact]
    public void Valid_request_has_no_errors() => Assert.Empty(Validate(Valid()));

    [Fact]
    public void Empty_customer_is_rejected() =>
        Assert.Contains("customerId", Validate(Valid() with { CustomerId = Guid.Empty }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tok_")]
    [InlineData("4242424242424242")] // a card number is not a token
    [InlineData("4242 4242 4242 4242")]
    [InlineData("tok_test_ok; DROP TABLE orders")]
    [InlineData("tok_test_ok\n")] // a trailing newline must not slip past the anchor
    [InlineData("tok_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // too long
    public void Anything_that_is_not_token_shaped_is_rejected(string? token) =>
        Assert.Contains("paymentToken", Validate(Valid() with { PaymentToken = token }));

    [Theory]
    [InlineData("tok_4111111111111111")] // Visa test number
    [InlineData("tok_test_5555555555554444")] // Mastercard test number
    [InlineData("tok_4111_1111_1111_1111")]
    [InlineData("tok_378282246310005")] // 15-digit American Express test number
    [InlineData("tok_x4242424242424242x")]
    public void Token_with_a_card_number_inside_is_rejected(string token) =>
        Assert.Equal(
            ["paymentToken must not contain a card number."],
            Validate(Valid() with { PaymentToken = token })["paymentToken"]);

    [Theory]
    [InlineData("tok_test_visa")]
    [InlineData("tok_test_insufficient_funds")]
    [InlineData("tok_order_123456789012")] // twelve digits: too short for a card number
    [InlineData("tok_8377835337406812")] // sixteen digits with no card number in them: no window passes Luhn
    public void Ordinary_tokens_are_accepted(string token) =>
        Assert.Empty(Validate(Valid() with { PaymentToken = token }));

    [Fact]
    public void Missing_or_empty_lines_are_rejected()
    {
        Assert.Contains("lines", Validate(Valid() with { Lines = null }));
        Assert.Contains("lines", Validate(Valid() with { Lines = [] }));
    }

    [Fact]
    public void Too_many_lines_are_rejected()
    {
        var lines = Enumerable.Range(0, OrderEndpoints.MaxLines + 1)
            .Select(_ => new PlaceOrderLine(Guid.NewGuid(), 1)).ToList();

        Assert.Contains("lines", Validate(Valid() with { Lines = lines }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(OrderEndpoints.MaxQuantityPerProduct + 1)]
    public void Out_of_range_quantity_is_rejected(int quantity) =>
        Assert.Contains("lines", Validate(
            Valid() with { Lines = [new PlaceOrderLine(Guid.NewGuid(), quantity)] }));

    [Fact]
    public void Empty_product_id_is_rejected() =>
        Assert.Contains("lines", Validate(
            Valid() with { Lines = [new PlaceOrderLine(Guid.Empty, 1)] }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("key/with/slashes")]
    [InlineData("clé")]
    [InlineData("key\n")]
    public void Missing_or_malformed_idempotency_key_is_rejected(string? key) =>
        Assert.Contains("idempotencyKey", Validate(Valid(), key));

    [Fact]
    public void Idempotency_key_longer_than_the_column_is_rejected()
    {
        Assert.Empty(Validate(Valid(), new string('k', Order.MaxIdempotencyKeyLength)));
        Assert.Contains("idempotencyKey", Validate(Valid(), new string('k', Order.MaxIdempotencyKeyLength + 1)));
    }

    [Theory]
    [InlineData("0193b6f0-6d2c-7cc1-9f3e-2b8a1d4c5e6f")]
    [InlineData("0193b6f06d2c7cc19f3e2b8a1d4c5e6f")]
    [InlineData("checkout_42-retry")]
    public void Ordinary_idempotency_keys_are_accepted(string key) =>
        Assert.Empty(Validate(Valid(), key));

    [Fact]
    public void Request_hash_ignores_line_order()
    {
        Guid desk = Guid.NewGuid(), lamp = Guid.NewGuid();

        Assert.Equal(
            OrderEndpoints.RequestHash("tok_test_ok", new Dictionary<Guid, int> { [desk] = 1, [lamp] = 2 }),
            OrderEndpoints.RequestHash("tok_test_ok", new Dictionary<Guid, int> { [lamp] = 2, [desk] = 1 }));
    }

    [Fact]
    public void Request_hash_changes_with_the_token_the_products_or_the_quantities()
    {
        Guid desk = Guid.NewGuid(), lamp = Guid.NewGuid();
        var hash = OrderEndpoints.RequestHash("tok_test_ok", new Dictionary<Guid, int> { [desk] = 1 });

        Assert.NotEqual(hash, OrderEndpoints.RequestHash("tok_test_other", new Dictionary<Guid, int> { [desk] = 1 }));
        Assert.NotEqual(hash, OrderEndpoints.RequestHash("tok_test_ok", new Dictionary<Guid, int> { [lamp] = 1 }));
        Assert.NotEqual(hash, OrderEndpoints.RequestHash("tok_test_ok", new Dictionary<Guid, int> { [desk] = 2 }));
        Assert.Matches("^[0-9a-f]{64}$", hash);
    }
}
