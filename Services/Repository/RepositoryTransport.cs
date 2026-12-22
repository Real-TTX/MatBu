namespace MatBu.Services.Repository;

/// <summary>
/// Carries one operation of a session to wherever the repository is and brings its answer back. The operations are those of <see cref="IRepositorySession"/>;
/// how they look as bytes is defined in RepositoryWire. The same request may arrive twice.
/// </summary>
public interface IRepositoryTransport : IAsyncDisposable
{
    Task<byte[]> InvokeAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}
