using TaskApp.Core;

namespace TaskApp.Core.Tests;

public class AskedOfMatchTests
{
    [Theory]
    [InlineData("Jose", "José Ortega <jose.ortega@example.test>")]
    [InlineData("José", "Jose Ortega <jose.ortega@example.test>")]
    [InlineData("Zoë Åkesson", "Zoe Akesson <zoe.akesson@example.test>")]
    [InlineData("Soren", "Søren Holm <soren.holm@example.test>")]
    [InlineData("Lukasz Nowak", "Łukasz Nowak <l.nowak@example.test>")]
    [InlineData("Strauss", "Anna Strauß <anna.strauss@example.test>")]
    [InlineData("Aesir", "Æsir Berg <aesir.berg@example.test>")]
    [InlineData("Jose", "J. Ortega <josé.ortega@example.test>")] // an accent in the address local part
    public void Accents_do_not_stop_a_name_matching(string askedOf, string recipient)
    {
        Assert.Equal(recipient, AskedOfMatch.Recipient(askedOf, [recipient, "Priya Shah <priya.shah@example.test>"], ["Alex Rivera"], ["alex@example.test"]));
    }

    [Fact]
    public void Folded_tokens_are_plain_lower_case_words()
    {
        Assert.Equal(new[] { "jose", "ortega" }.Order(), AskedOfMatch.NameTokens("José Ortega").Order());
        Assert.Equal(AskedOfMatch.NameTokens("José Ortega"), AskedOfMatch.NameTokens("José Ortega")); // decomposed and composed
    }

    [Fact]
    public void An_owner_name_with_an_accent_still_excludes_the_owner()
    {
        Assert.Null(AskedOfMatch.Recipient("Jose", ["José Ortega <jose@example.test>"], ["Jose Ortega"], []));
    }
}
