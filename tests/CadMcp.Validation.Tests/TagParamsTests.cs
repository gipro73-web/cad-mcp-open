using System.Text.Json.Nodes;
using CadMcp.Host.Core;
using CadMcp.Validation.Common;
using CadMcp.Validation.TagParams;
using CadMcp.Validation.Vrs;
using Xunit;

namespace CadMcp.Validation.Tests;

public sealed class TagParamsTests
{
    private const string GuidStep = "2053632e-a3a5-4649-8385-53e568c74a49";
    private const string GuidLen = "a44c33f4-093c-4484-aa22-279b9c853f74";

    [Fact]
    public void OwnershipStampVectors_All23MatchHostCoreAndExpectedKind()
    {
        var vecs = TestPaths.LoadJsonObject("tests", "vectors", "ownership_stamp_v4.json");
        var expectedOwner = vecs["expected_owner"]!.GetValue<string>();
        var cases = vecs["cases"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(23, cases.Count);

        foreach (var c in cases)
        {
            var owner = ValidationJson.GetOptionalString(c, "owner");
            var stored = ValidationJson.GetOptionalString(c, "digest");
            var actualUid = ValidationJson.GetOptionalString(c, "unique_id");
            var expectedKind = ValidationJson.RequireString(c["kind"], "kind");

            var viaValidator = TagParamsValidator.ClassifyStamp(owner, stored, actualUid, expectedOwner);
            var viaHostCore = OwnershipStamp.Name(OwnershipStamp.Classify(owner, stored, expectedOwner, actualUid ?? ""));

            Assert.Equal(expectedKind, viaValidator);
            Assert.Equal(expectedKind, viaHostCore);
        }

        // Null actual_unique_id with valid v4 stamp -> copied
        Assert.Equal("copied", TagParamsValidator.ClassifyStamp(expectedOwner, "v4|uid-1|hash", null, expectedOwner));
    }

    [Fact]
    public void Reaud003_FreeFormWithSpacingMm_AlwaysUnsupportedBeforeShortcut()
    {
        var entry = new JsonObject { ["source"] = "bar_spacing_where_native_empty" };
        foreach (JsonNode? spacing in new JsonNode?[] { JsonValue.Create(200.0), null, JsonValue.Create(0.0) })
        {
            var native = new JsonObject
            {
                ["layout_rule"] = "MaximumSpacing",
                ["quantity"] = 5,
                ["is_shape_driven"] = false,
                ["spacing_mm"] = spacing?.DeepClone(),
                ["gaps_mm"] = null,
            };
            var (val, state) = TagParamsValidator.Expectation(entry, native);
            Assert.Null(val);
            Assert.Equal("unsupported", state);
        }
    }
}
