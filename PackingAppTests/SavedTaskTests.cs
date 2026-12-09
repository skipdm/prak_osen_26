using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PackingApp;
using PackingApp.Storage;
using PackingLib;

namespace PackingAppTests;

public sealed class SavedTaskTests : IDisposable
{
    private readonly DirectoryInfo tempDirectory = Directory.CreateTempSubdirectory("packing-app-tests-");
    private string DatabasePath => Path.Combine(tempDirectory.FullName, "tasks.db");

    [Fact]
    public void ListNames_ReturnsSavedNamesInOrder()
    {
        SavedTaskStore store = new SavedTaskStore(DatabasePath);
        Assert.Empty(store.ListNames());

        Assert.True(store.TrySave("Январь", CreateState(generation: 1)));
        Assert.True(store.TrySave("Декабрь", CreateState(generation: 25)));

        SavedTaskStore reopenedStore = new SavedTaskStore(DatabasePath);
        Assert.Equal(new[] { "Декабрь", "Январь" }, reopenedStore.ListNames());
        Assert.Equal(25, reopenedStore.Load("Декабрь").Generation);
        Assert.Equal(1, reopenedStore.Load("Январь").Generation);
    }

    [Fact]
    public void Load_RestoresParametersGenerationAndPopulationInOrder()
    {
        OptimizationState saved = CreateState(generation: 42);
        Assert.True(new SavedTaskStore(DatabasePath).TrySave("Поколение 42", saved));

        OptimizationState restored = new SavedTaskStore(DatabasePath).Load("Поколение 42");

        AssertStateEqual(saved, restored);
    }

    [Fact]
    public void TrySave_DuplicateNamePreservesOriginalTask()
    {
        SavedTaskStore store = new SavedTaskStore(DatabasePath);
        OptimizationState original = CreateState(generation: 12);
        Assert.True(store.TrySave("Моя задача", original));

        Assert.False(store.TrySave("Моя задача", CreateState(generation: 48, populationSize: 15)));

        Assert.Equal("Моя задача", Assert.Single(store.ListNames()));
        AssertStateEqual(original, store.Load("Моя задача"));
    }

    [Fact]
    public void TrySave_WhenCoordinateInsertFails_RollsBackEntireTask()
    {
        SavedTaskStore store = new SavedTaskStore(DatabasePath);
        OptimizationState original = CreateState(generation: 1);
        Assert.True(store.TrySave("Первая задача", original));
        const int populationSize = 1500;
        ExecuteSql($"""
            CREATE TRIGGER RejectLastIndividual BEFORE INSERT ON SquarePositions
            WHEN NEW.IndividualPosition = {populationSize - 1}
            BEGIN
                SELECT RAISE(ABORT, 'test coordinate insert failure');
            END;
            """);

        OptimizationState interrupted = CreateState(generation: 2, populationSize: populationSize);
        var error = Assert.Throws<DbUpdateException>(() => store.TrySave("Прерванная запись", interrupted));

        Assert.Contains("test coordinate insert failure", error.GetBaseException().Message);
        Assert.Equal("Первая задача", Assert.Single(store.ListNames()));
        AssertStateEqual(original, store.Load("Первая задача"));
        Assert.Throws<InvalidDataException>(() => store.Load("Прерванная запись"));
    }

    [Fact]
    public void Load_RejectsIncompletePopulation()
    {
        SavedTaskStore store = new SavedTaskStore(DatabasePath);
        Assert.True(store.TrySave("Неполная задача", CreateState(generation: 7)));
        ExecuteSql("DELETE FROM SquarePositions WHERE IndividualPosition = 10 AND Position = 2");

        Assert.Throws<InvalidDataException>(() => store.Load("Неполная задача"));
    }

    [Fact]
    public async Task NextGenerationAsync_UsesParentsAndMutationFromSavedState()
    {
        OptimizationState saved = CreateState(generation: 42);
        Assert.True(new SavedTaskStore(DatabasePath).TrySave("Возобновляемая задача", saved));
        OptimizationState restored = new SavedTaskStore(DatabasePath).Load("Возобновляемая задача");
        Individual[] parents = saved.Population[..(saved.Population.Length / 2)];
        Individual[] children = Enumerable.Range(100, saved.Population.Length - parents.Length)
            .Select(offset => CreateIndividual(offset, gap: 0)).ToArray();
        int requestCount = 0;
        using HttpClient client = new HttpClient(new WorkerHandler(async (message, cancellationToken) =>
        {
            requestCount++;
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("/children", message.RequestUri!.AbsolutePath);
            var request = await Assert.IsAssignableFrom<HttpContent>(message.Content)
                .ReadFromJsonAsync<ChildrenRequest>(cancellationToken: cancellationToken);
            Assert.NotNull(request);
            Assert.Equal(new[] { 3, 2, 1 }, request.Sizes);
            Assert.Equal(saved.Parameters.MutationProbability, request.MutationProbability);
            Assert.Equal(children.Length, request.Count);
            AssertPopulationEqual(parents, request.Parents);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(children) };
        }));
        DistributedAlgorithm algorithm = new DistributedAlgorithm(restored, [new ServiceInfo("127.0.0.1:5000")], client);

        await algorithm.NextGenerationAsync();

        Assert.Equal(1, requestCount);
        OptimizationState? next = algorithm.CaptureState();
        Assert.NotNull(next);
        Assert.Equal(saved.Generation + 1, next.Generation);
        Assert.Equal(saved.Parameters, next.Parameters);
        Assert.Equal(parents.Concat(children).Select(individual => individual.X[0]).Order(),
            next.Population.Select(individual => individual.X[0]).Order());
        Assert.Equal(18, algorithm.Best.Area);
        AssertStateEqual(saved, restored);
    }

    private static OptimizationState CreateState(int generation, int populationSize = 11)
    {
        OptimizationParameters parameters = new OptimizationParameters(1, 1, 1, populationSize, 0.27);
        Individual[] population = Enumerable.Range(0, populationSize)
            .Select(index => CreateIndividual(populationSize - index, gap: 1 + index / 2)).ToArray();
        return new OptimizationState(parameters, generation, population);
    }

    private static Individual CreateIndividual(int offset, int gap) => new Individual
    {
        X = [offset, offset + 3, offset + 5 + gap],
        Y = [offset - 1, offset, offset + 1],
        Area = 3 * (6 + gap)
    };

    private static void AssertStateEqual(OptimizationState expected, OptimizationState actual)
    {
        Assert.Equal(expected.Parameters, actual.Parameters);
        Assert.Equal(expected.Generation, actual.Generation);
        AssertPopulationEqual(expected.Population, actual.Population);
    }

    private static void AssertPopulationEqual(Individual[] expected, Individual[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].X, actual[i].X);
            Assert.Equal(expected[i].Y, actual[i].Y);
            Assert.Equal(expected[i].Area, actual[i].Area);
        }
    }

    private void ExecuteSql(string sql)
    {
        using SqliteConnection connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        using SqliteConnection connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            ForeignKeys = true
        }.ToString());
        SqliteConnection.ClearPool(connection);
        tempDirectory.Delete(recursive: true);
    }

    private sealed class WorkerHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
