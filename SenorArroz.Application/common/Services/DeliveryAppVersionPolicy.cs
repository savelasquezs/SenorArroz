using Microsoft.Extensions.Options;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Application.Options;
using SenorArroz.Domain.Exceptions;

namespace SenorArroz.Application.Common.Services;

public sealed class DeliveryAppVersionPolicy(
    IOptions<DeliveryAppVersionOptions> options) : IDeliveryAppVersionPolicy
{
    private readonly DeliveryAppVersionOptions _options = options.Value;

    public DeliveryAppVersionEvaluation Evaluate(DeliveryAppClientVersion? clientVersion)
    {
        var versionName = clientVersion?.VersionName?.Trim();
        var compatible = !_options.Enabled ||
            clientVersion is not null && !string.IsNullOrEmpty(versionName) &&
            string.Equals(clientVersion.PackageName?.Trim(), DeliveryAppVersionOptions.RequiredPackageName, StringComparison.Ordinal) &&
            clientVersion.BuildNumber is int build && IsSupported(versionName, build);

        return new DeliveryAppVersionEvaluation(
            _options.RequiredVersionName,
            _options.MinimumBuildNumber,
            _options.PlayStoreUrl,
            !compatible);
    }

    private bool IsSupported(string versionName, int build)
    {
        var publishedVersion = string.Equals(versionName, _options.RequiredVersionName.Trim(), StringComparison.Ordinal)
            || string.Equals(versionName, _options.AdditionalSupportedVersionName?.Trim(), StringComparison.Ordinal);
        if (publishedVersion) return build >= _options.MinimumBuildNumber;

        return _options.MinimumCandidateBuildNumber > 0 && build >= _options.MinimumCandidateBuildNumber &&
            string.Equals(versionName, _options.CandidateVersionName?.Trim(), StringComparison.Ordinal);
    }

    public void EnsureCompatible(DeliveryAppClientVersion? clientVersion)
    {
        var evaluation = Evaluate(clientVersion);
        if (evaluation.UpdateRequired)
        {
            throw new DeliveryAppUpdateRequiredException(
                evaluation.RequiredVersion,
                evaluation.MinimumBuild,
                evaluation.PlayStoreUrl);
        }
    }
}
