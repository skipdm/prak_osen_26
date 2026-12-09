using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PackingLib;

namespace PackingApp.Storage;

internal sealed class SavedTaskStore(string databasePath)
{
    private const int TargetBatchSize = 4096;
    private readonly string databasePath = Path.GetFullPath(databasePath);

    public string[] ListNames()
    {
        using TaskDbContext db = OpenDatabase();
        return db.Tasks.Select(task => task.Name).OrderBy(name => name).ToArray();
    }

    public bool TrySave(string name, OptimizationState state)
    {
        using TaskDbContext db = OpenDatabase();
        using var transaction = db.Database.BeginTransaction();

        if (db.Tasks.Any(task => task.Name == name))
            return false;

        OptimizationParameters parameters = state.Parameters;
        SavedTask task = new SavedTask
        {
            Name = name,
            Count1 = parameters.Count1,
            Count2 = parameters.Count2,
            Count3 = parameters.Count3,
            PopulationSize = parameters.PopulationSize,
            MutationProbability = parameters.MutationProbability,
            Generation = state.Generation
        };
        db.Tasks.Add(task);
        db.SaveChanges();

        int individualsPerBatch = Math.Max(1, TargetBatchSize / (parameters.Count1 + parameters.Count2 + parameters.Count3));
        for (int first = 0; first < state.Population.Length; first += individualsPerBatch)
        {
            int end = Math.Min(first + individualsPerBatch, state.Population.Length);
            for (int i = first; i < end; i++)
            {
                db.Individuals.Add(new SavedIndividual { TaskId = task.Id, Position = i });
                Individual individual = state.Population[i];
                for (int j = 0; j < individual.X.Length; j++)
                {
                    db.SquarePositions.Add(new SquarePosition
                    {
                        TaskId = task.Id,
                        IndividualPosition = i,
                        Position = j,
                        X = individual.X[j],
                        Y = individual.Y[j]
                    });
                }
            }

            db.SaveChanges();
            db.ChangeTracker.Clear();
        }

        transaction.Commit();
        return true;
    }

    public OptimizationState Load(string name)
    {
        using TaskDbContext db = OpenDatabase();
        SavedTask task = db.Tasks.AsNoTracking().SingleOrDefault(task => task.Name == name)
            ?? throw new InvalidDataException("Сохранённая задача не найдена");

        if (task.Count1 is < 0 or > 200 || task.Count2 is < 0 or > 200 || task.Count3 is < 0 or > 200
            || task.Count1 + task.Count2 + task.Count3 == 0 || task.PopulationSize is < 10 or > 10000
            || !double.IsFinite(task.MutationProbability) || task.MutationProbability is < 0 or > 1 || task.Generation < 0)
        {
            throw new InvalidDataException("Неверные параметры сохранённой задачи");
        }

        OptimizationParameters parameters = new OptimizationParameters(task.Count1, task.Count2, task.Count3, task.PopulationSize, task.MutationProbability);
        int[] sizes = GeneticOperations.CreateSizes(task.Count1, task.Count2, task.Count3);
        Individual[] population = new Individual[task.PopulationSize];
        int coordinateCount = 0;

        var squares = db.SquarePositions.AsNoTracking().Where(square => square.TaskId == task.Id)
            .OrderBy(square => square.IndividualPosition).ThenBy(square => square.Position);

        foreach (SquarePosition square in squares)
        {
            int individualPosition = coordinateCount / sizes.Length;
            int squarePosition = coordinateCount % sizes.Length;
            if (individualPosition >= population.Length || square.IndividualPosition != individualPosition || square.Position != squarePosition)
                throw new InvalidDataException("Неверные координаты сохранённой популяции");

            if (squarePosition == 0)
                population[individualPosition] = new Individual(sizes.Length);

            population[individualPosition].X[squarePosition] = square.X;
            population[individualPosition].Y[squarePosition] = square.Y;
            coordinateCount++;
        }

        if (coordinateCount != population.Length * sizes.Length)
            throw new InvalidDataException("Сохранённая популяция неполна");

        GeneticOperations operations = new GeneticOperations(sizes);
        foreach (Individual individual in population)
            individual.Area = operations.CalculateArea(individual);

        return new OptimizationState(parameters, task.Generation, population);
    }

    private TaskDbContext OpenDatabase()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        string connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true }.ToString();
        var options = new DbContextOptionsBuilder<TaskDbContext>().UseSqlite(connectionString).Options;
        TaskDbContext db = new TaskDbContext(options);
        try
        {
            db.Database.EnsureCreated();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }
}
