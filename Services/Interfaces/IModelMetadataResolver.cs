using Athena.UI.Models;

namespace Athena.UI.Services.Interfaces;

public interface IModelMetadataResolver
{
    ResolvedModelMetadata Resolve(
        OpenAiProviderConfiguration provider,
        ProviderModelDescriptor model,
        ProviderModelMetadataProfile? profile,
        ModelCatalogSnapshot snapshot);

    ResolvedModelMetadata ResolveForCapabilities(
        OpenAiProviderConfiguration provider,
        ProviderModelDescriptor model,
        ProviderModelMetadataProfile? profile,
        ModelCatalogSnapshot snapshot) =>
        Resolve(provider, model, profile, snapshot);
}
