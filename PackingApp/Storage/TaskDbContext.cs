using Microsoft.EntityFrameworkCore;

namespace PackingApp.Storage;

internal sealed class TaskDbContext(DbContextOptions<TaskDbContext> options) : DbContext(options)
{
    public DbSet<SavedTask> Tasks => Set<SavedTask>();
    public DbSet<SavedIndividual> Individuals => Set<SavedIndividual>();
    public DbSet<SquarePosition> SquarePositions => Set<SquarePosition>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SavedTask>().HasIndex(task => task.Name).IsUnique();

        modelBuilder.Entity<SavedIndividual>().HasKey(individual => new { individual.TaskId, individual.Position });
        modelBuilder.Entity<SavedIndividual>().HasOne<SavedTask>().WithMany().HasForeignKey(individual => individual.TaskId);

        modelBuilder.Entity<SquarePosition>().HasKey(square => new { square.TaskId, square.IndividualPosition, square.Position });
        modelBuilder.Entity<SquarePosition>().HasOne<SavedIndividual>().WithMany()
            .HasForeignKey(square => new { square.TaskId, square.IndividualPosition });
    }
}

internal sealed class SavedTask
{
    public int Id { get; set; }
    public required string Name { get; init; }
    public int Count1 { get; init; }
    public int Count2 { get; init; }
    public int Count3 { get; init; }
    public int PopulationSize { get; init; }
    public double MutationProbability { get; init; }
    public int Generation { get; init; }
}

internal sealed class SavedIndividual
{
    public int TaskId { get; init; }
    public int Position { get; init; }
}

internal sealed class SquarePosition
{
    public int TaskId { get; init; }
    public int IndividualPosition { get; init; }
    public int Position { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
}
