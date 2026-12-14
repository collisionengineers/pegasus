using Pegasus.Core.Documents;

namespace Pegasus.Core.Tests.Documents;

public sealed class CaseImageFilingTests
{
    private static readonly string Hash = new('a', 64);

    [Theory]
    [InlineData(DocumentSemanticRole.Image, "image/jpeg", true)]
    [InlineData(DocumentSemanticRole.Image, " IMAGE/PNG ", true)]
    [InlineData(DocumentSemanticRole.Image, "image/webp", false)]
    [InlineData(DocumentSemanticRole.Image, "image/svg+xml", false)]
    [InlineData(DocumentSemanticRole.Image, "application/pdf", false)]
    [InlineData(DocumentSemanticRole.Other, "image/jpeg", false)]
    [InlineData(DocumentSemanticRole.ValuationEvidence, "image/png", false)]
    [InlineData(DocumentSemanticRole.Instruction, "application/pdf", false)]
    public void OnlyCasePicturesEnterTheReservation(
        DocumentSemanticRole role, string mediaType, bool expected)
    {
        var images = CaseImageFiling.Prepare([new("incoming", role, mediaType, Hash)]);

        Assert.Equal(expected, images.Count != 0);
    }

    [Fact]
    public void IdenticalBytesHaveOneCandidateOwnerAndEachArrivalKeepsItsUploadIdentity()
    {
        var asset = Guid.NewGuid();
        var staged = Guid.NewGuid();
        var images = CaseImageFiling.Prepare(
        [
            new("paperwork", DocumentSemanticRole.Other, "image/jpeg", Hash),
            new("z", DocumentSemanticRole.Image, "image/jpeg", Hash.ToUpperInvariant(), IntakeAssetId: asset),
            new("a", DocumentSemanticRole.Image, "image/png", Hash, StagedReceiptId: staged),
            new("b", DocumentSemanticRole.Image, "image/jpeg", Hash)
        ]);

        Assert.Equal(
            [
                new CaseImageFiling("z", Hash, asset, null, FirstForHash: true),
                new CaseImageFiling("a", Hash, null, staged, FirstForHash: false),
                new CaseImageFiling("b", Hash, null, null, FirstForHash: false)
            ],
            images);
    }

    [Fact]
    public void DifferentStoredBytesOfTheSamePhotographCanBothBeFiled()
    {
        var images = CaseImageFiling.Prepare(
        [
            new("compressed", DocumentSemanticRole.Image, "image/jpeg", Hash),
            new("full-size", DocumentSemanticRole.Image, "image/jpeg", new string('b', 64))
        ]);

        Assert.Collection(images,
            compressed => Assert.True(compressed.FirstForHash),
            original => Assert.True(original.FirstForHash));
    }

    [Fact]
    public void ADeclaredUploadCanBindOneVerifiedAssetAndReplayTheOriginalRoster()
    {
        var staged = Guid.NewGuid();
        var asset = Guid.NewGuid();
        var incoming = new CaseImageFiling("upload", Hash, null, staged, FirstForHash: true);
        var processed = incoming with { IntakeAssetId = asset };

        Assert.True(processed.Matches(Hash, null, staged));
        Assert.True(incoming.Matches(Hash, asset, staged));
        Assert.True(processed.Matches(Hash, asset, staged));
        Assert.False(processed.Matches(Hash, Guid.NewGuid(), staged));
        Assert.False(processed.Matches(Hash, asset, Guid.NewGuid()));
        Assert.False(processed.Matches(new string('b', 64), asset, staged));
    }

    [Fact]
    public void WithoutAStagedReceiptTheAssetMustMatchExactly()
    {
        var asset = Guid.NewGuid();
        var image = new CaseImageFiling("linked", Hash, asset, null, FirstForHash: true);

        Assert.True(image.Matches(Hash, asset, null));
        Assert.False(image.Matches(Hash, null, null));
        Assert.False(image.Matches(Hash, asset, Guid.NewGuid()));
        Assert.False((image with { IntakeAssetId = null }).Matches(Hash, asset, null));
    }

    [Fact]
    public void AnOperationCannotIdentifyTwoArrivalsInTheBatch()
    {
        var first = new CaseImageCandidate("one", DocumentSemanticRole.Image, "image/png", Hash);

        Assert.Throws<ArgumentException>(() =>
            CaseImageFiling.Prepare([first, first with { OperationKey = "ONE", Sha256 = new string('c', 64) }]));
    }

    [Fact]
    public void InvalidKeysAndHashesCannotBeTruncatedIntoClaims()
    {
        var candidate = new CaseImageCandidate("one", DocumentSemanticRole.Image, "image/png", Hash);

        Assert.Throws<ArgumentException>(() => CaseImageFiling.Prepare([candidate with { OperationKey = " " }]));
        Assert.Throws<ArgumentException>(() => CaseImageFiling.Prepare([candidate with { OperationKey = new string('k', 257) }]));
        Assert.Throws<ArgumentException>(() => CaseImageFiling.Prepare([candidate with { Sha256 = Hash[..63] }]));
        Assert.Throws<ArgumentException>(() => CaseImageFiling.Prepare([candidate with { Sha256 = Hash + "a" }]));
        Assert.Throws<ArgumentException>(() => CaseImageFiling.Prepare([candidate with { Sha256 = new string('g', 64) }]));
    }
}
