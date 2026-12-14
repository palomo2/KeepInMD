using KeepInMD.Domain;

namespace KeepInMD.Tests.Domain;

public class DocKeyValidatorTests
{
    [Theory]
    [InlineData("my-key")]
    [InlineData("a")]
    [InlineData("doc2")]
    [InlineData("keepinmd-architecture-brief-v2")]
    [InlineData("a-b-c-1-2-3")]
    public void ValidSlugs(string docKey)
    {
        Assert.True(DocKeyValidator.IsValid(docKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("My-Key")]       // uppercase
    [InlineData("-leading")]     // leading hyphen
    [InlineData("trailing-")]    // trailing hyphen
    [InlineData("double--hyphen")]
    [InlineData("with space")]
    [InlineData("with_underscore")]
    [InlineData("with.dot")]
    [InlineData("ünïcode")]
    public void InvalidSlugs(string? docKey)
    {
        Assert.False(DocKeyValidator.IsValid(docKey));
    }

    [Fact]
    public void ValidateThrowsValidationError()
    {
        var ex = Assert.Throws<KeepInMdException>(() => DocKeyValidator.Validate("Bad Key"));
        Assert.Equal(ErrorCode.Validation, ex.Code);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal(8, ex.OpId.Length);
    }

    [Fact]
    public void ValidateAcceptsMaxLengthSlug()
    {
        var docKey = new string('a', DocKeyValidator.MaxLength);
        DocKeyValidator.Validate(docKey); // no throw
    }

    [Fact]
    public void ValidateRejectsOverlongSlug()
    {
        var docKey = new string('a', DocKeyValidator.MaxLength + 1);
        var ex = Assert.Throws<KeepInMdException>(() => DocKeyValidator.Validate(docKey));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }
}

public class PathGuardTests
{
    [Fact]
    public void ResolvesInsideRoot()
    {
        var result = PathGuard.EnsureInside(@"C:\store", "guides/note.md");
        Assert.Equal(@"C:\store\guides\note.md", result);
    }

    [Theory]
    [InlineData("../evil.md")]
    [InlineData("guides/../../evil.md")]
    [InlineData("/etc/passwd")]
    public void EscapesThrowValidationError(string relativePath)
    {
        var ex = Assert.Throws<KeepInMdException>(() => PathGuard.EnsureInside(@"C:\store", relativePath));
        Assert.Equal(ErrorCode.Validation, ex.Code);
    }

    [Fact]
    public void EmptyPathThrows()
    {
        Assert.Throws<KeepInMdException>(() => PathGuard.EnsureInside(@"C:\store", "  "));
    }
}

public class ContentHasherTests
{
    [Fact]
    public void KnownSha256Vector()
    {
        // echo -n "abc" | sha256sum
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            ContentHasher.Sha256Hex("abc"));
    }

    [Fact]
    public void BytesAndStringAgree()
    {
        var text = "ciao — áéí 🤖";
        Assert.Equal(
            ContentHasher.Sha256Hex(text),
            ContentHasher.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(text)));
    }
}