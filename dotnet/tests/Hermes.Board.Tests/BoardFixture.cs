namespace Hermes.Board.Tests;

public abstract class BoardFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("hermes-board-");
    protected string Home => Path.Combine(_root.FullName, "profile");
    protected BoardStore Board { get; }
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected BoardFixture() => Board = new BoardStore(Home);

    public void Dispose()
    {
        _root.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
