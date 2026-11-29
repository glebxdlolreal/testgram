using MyTelegram.Converters.Mappers.LatestLayer;
using MyTelegram.Messenger.Converters.ConverterServices;
using Moq;
using MyTelegram.ReadModel.Interfaces;
using MyTelegram.Schema;

namespace MyTelegram.Messenger.Tests.Bots;

/// <summary>
/// Feature: bots carry no phone number, and a bot deleted through @BotFather reaches clients the way
/// prod sends any deleted account: <c>user{deleted, id, access_hash}</c>, rendered as Deleted Account.
/// </summary>
public class DeletedBotUserTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("")]
    [InlineData(null)]
    public void A_bot_has_no_phone_number(string? stored)
    {
        var user = new UserMapper().Map(ReadModel(600000000038, stored, bot: true));

        user.Phone.ShouldBeNull();
    }

    [Fact]
    public void An_account_without_a_number_has_no_phone_and_a_user_keeps_theirs()
    {
        new UserMapper().Map(ReadModel(2010001, "")).Phone.ShouldBeNull();
        new UserMapper().Map(ReadModel(2010001, "79991234567")).Phone.ShouldBe("79991234567");
    }

    [Fact]
    public void A_deleted_bot_is_only_id_access_hash_and_deleted()
    {
        var user = new UserMapper().Map(ReadModel(600000000038, "0", bot: true));
        user.BotCanEdit = true;

        var deleted = (TUser)UserConverterService.ToDeletedUser(user);

        deleted.Deleted.ShouldBeTrue();
        deleted.Id.ShouldBe(600000000038);
        deleted.AccessHash.ShouldBe(42);
        deleted.Bot.ShouldBeFalse();
        deleted.BotInfoVersion.ShouldBeNull();
        deleted.BotCanEdit.ShouldBeFalse();
        deleted.FirstName.ShouldBeNull();
        deleted.Username.ShouldBeNull();
        deleted.Phone.ShouldBeNull();
        deleted.Photo.ShouldBeNull();
        deleted.BotInlinePlaceholder.ShouldBeNull();

        // Serializing must not trip over the bot flag's shared bot_info_version field.
        deleted.ComputeFlag();
        ((deleted.Flags >> 14) & 1).ShouldBe(0);
        ((deleted.Flags >> 13) & 1).ShouldBe(1);
    }

    private static IUserReadModel ReadModel(long userId, string? phone, bool bot = false)
    {
        var mock = new Mock<IUserReadModel>();
        mock.SetupGet(p => p.UserId).Returns(userId);
        mock.SetupGet(p => p.AccessHash).Returns(42);
        mock.SetupGet(p => p.Bot).Returns(bot);
        mock.SetupGet(p => p.PhoneNumber).Returns(phone!);
        mock.SetupGet(p => p.FirstName).Returns(bot ? "Parity Probe" : "A");
        mock.SetupGet(p => p.UserName).Returns(bot ? "parity63140bot" : null);
        mock.SetupGet(p => p.BotInfoVersion).Returns(bot ? 3 : null);
        mock.SetupGet(p => p.BotInlinePlaceholder).Returns(bot ? "search" : null);

        return mock.Object;
    }
}
