using Xunit;
using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.UnitTests;

public class ReceiptTests
{
    [Theory]
    [InlineData(Receipt.Delivered, Receipt.None, true)]
    [InlineData(Receipt.Delivered, Receipt.Ignored, true)]
    [InlineData(Receipt.Delivered, Receipt.NeedsKey, true)]
    [InlineData(Receipt.Delivered, Receipt.Delivered, false)]
    [InlineData(Receipt.NeedsKey, Receipt.None, true)]
    [InlineData(Receipt.NeedsKey, Receipt.Delivered, false)]
    [InlineData(Receipt.Ignored, Receipt.Delivered, false)]
    [InlineData(Receipt.Unreadable, Receipt.NeedsKey, false)]
    [InlineData(Receipt.None, Receipt.Ignored, false)]
    public void AReceipt_OnlyMovesUp(Receipt heard, Receipt known, bool replaces) => Assert.Equal(replaces, heard.Replaces(known));

    [Theory]
    [InlineData(Receipt.None, false)]
    [InlineData(Receipt.Delivered, false)]
    [InlineData(Receipt.Ignored, true)]
    [InlineData(Receipt.NeedsKey, true)]
    [InlineData(Receipt.Unreadable, true)]
    public void OnlyARefusal_ReadsAsNotReceived(Receipt receipt, bool notReceived)
        => Assert.Equal(notReceived, new ChatMessage(7, 2, 4, "n", "t", null, true, true, DateTime.UtcNow, Receipt: receipt).NotReceived);
}
