using System.Text;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// Reading an icon address out of a thumbnails response.
/// </summary>
/// <remarks>
/// The endpoint answers HTTP 200 in several shapes that carry no usable image, so "did
/// the request succeed" is not the question — what matters is telling a real icon from a
/// placeholder. These are the shapes Roblox actually returns; the Completed one is a real
/// response, captured from the endpoint.
/// </remarks>
public sealed class PlaceIconTests
{
    private static string? Read(string json) => PlaceLookup.ReadIconUrl(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void ACompletedIconYieldsItsAddress()
    {
        Assert.Equal(
            "https://tr.rbxcdn.com/180DAY-672284ae50f6bece92ce3c92c1ea6067/150/150/Image/Png/noFilter",
            Read("""
                {"data":[{"targetId":13058,"state":"Completed",
                "imageUrl":"https://tr.rbxcdn.com/180DAY-672284ae50f6bece92ce3c92c1ea6067/150/150/Image/Png/noFilter",
                "version":"TN3"}]}
                """));
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Blocked")]
    [InlineData("Error")]
    public void AnyStateButCompletedIsRefused(string state)
    {
        // Each of these still carries an imageUrl, and it points at Roblox's placeholder.
        // Taking it would put a grey square in the toolbar and call it the place's icon.
        Assert.Null(Read($$"""
            {"data":[{"targetId":1,"state":"{{state}}","imageUrl":"https://tr.rbxcdn.com/placeholder"}]}
            """));
    }

    [Fact]
    public void AnEmptyDataArrayIsNotAnIcon()
    {
        Assert.Null(Read("""{"data":[]}"""));
    }

    [Fact]
    public void AResponseWithoutDataIsNotAnIcon()
    {
        Assert.Null(Read("""{"errors":[{"code":0,"message":""}]}"""));
    }

    [Fact]
    public void AnEntryWithoutAnImageUrlIsNotAnIcon()
    {
        Assert.Null(Read("""{"data":[{"targetId":1,"state":"Completed"}]}"""));
    }

    [Fact]
    public void AnEntryWithoutAStateIsNotAnIcon()
    {
        // Absent is not Completed. A response shape this code does not recognise must not
        // be read optimistically.
        Assert.Null(Read("""{"data":[{"targetId":1,"imageUrl":"https://tr.rbxcdn.com/x"}]}"""));
    }

    [Fact]
    public void MalformedJsonIsNotAnIcon()
    {
        // The icon is decoration on an identity that already resolved, so a broken
        // response answers "no icon" rather than failing the lookup.
        Assert.Null(Read("not json at all"));
    }

    [Fact]
    public void AnEmptyBodyIsNotAnIcon()
    {
        Assert.Null(PlaceLookup.ReadIconUrl([]));
    }
}
