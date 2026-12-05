using StudentReminder.Core;

namespace StudentReminder.Ingestion;

/// <summary>Routes each source adapter id to its matching factory.</summary>
public sealed class RoutingSourceAdapterFactory : ISourceAdapterFactory
{
    private readonly IReadOnlyDictionary<string, ISourceAdapterFactory> factories;

    public RoutingSourceAdapterFactory(IReadOnlyDictionary<string, ISourceAdapterFactory> factories) =>
        this.factories = new Dictionary<string, ISourceAdapterFactory>(factories, StringComparer.Ordinal);

    public RoutingSourceAdapterFactory(ISourceAdapterFactory wxlocal, ISourceAdapterFactory qqlocal)
        : this(new Dictionary<string, ISourceAdapterFactory>(StringComparer.Ordinal)
        {
            ["wxlocal"] = wxlocal,
            ["qqlocal"] = qqlocal
        })
    {
    }

    public Task<IDataSourceAdapter> CreateAsync(SourceDefinition source, CancellationToken cancellationToken = default) =>
        factories.TryGetValue(source.Adapter, out var factory)
            ? factory.CreateAsync(source, cancellationToken)
            : throw new ArgumentException("不支持的数据源。", nameof(source));
}
