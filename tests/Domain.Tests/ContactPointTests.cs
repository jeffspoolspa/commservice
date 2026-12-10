using Domain.Contacts;

namespace Domain.Tests;

public class ContactPointTests
{
    [Theory]
    [InlineData("9125550142", "+19125550142")]
    [InlineData("(912) 555-0142", "+19125550142")]
    [InlineData("1-912-555-0142", "+19125550142")]
    [InlineData("+1 912 555 0142", "+19125550142")]
    public void A_north_american_number_becomes_e164(string raw, string expected) =>
        Assert.Equal(expected, PhoneNumber.Parse(raw).Value.Value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("555-0142")]
    [InlineData("912555014")]
    [InlineData("29125550142")]
    [InlineData("0125550142")]      // an area code never starts with 0
    [InlineData("9121550142")]      // an exchange never starts with 1
    [InlineData("912-555-0142 ext 5")]
    [InlineData("call the office")]
    public void Anything_else_is_refused_and_the_error_never_repeats_it(string? raw)
    {
        var parsed = PhoneNumber.Parse(raw);
        Assert.True(parsed.IsFailure);
        Assert.Equal("invalid_phone_number", parsed.Error.Code);
        if (!string.IsNullOrEmpty(raw)) Assert.DoesNotContain(raw, parsed.Error.Description);
    }

    [Theory]
    [InlineData(" Pat.Lee@Example.COM ", "pat.lee@example.com")]
    [InlineData("pat+pool@example.co", "pat+pool@example.co")]
    public void An_email_address_is_trimmed_and_lower_cased(string raw, string expected) =>
        Assert.Equal(expected, EmailAddress.Parse(raw).Value.Value);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pat")]
    [InlineData("pat@")]
    [InlineData("pat@localhost")]
    [InlineData("Pat Lee <pat@example.com>")]
    [InlineData("pat@example.com, sam@example.com")]
    public void What_is_not_one_address_is_refused(string? raw) =>
        Assert.Equal("invalid_email_address", EmailAddress.Parse(raw).Error.Code);
}
