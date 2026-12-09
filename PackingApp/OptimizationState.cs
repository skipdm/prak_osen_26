using PackingLib;

namespace PackingApp;

internal sealed record OptimizationParameters(int Count1, int Count2, int Count3, int PopulationSize, double MutationProbability);

internal sealed record OptimizationState(OptimizationParameters Parameters, int Generation, Individual[] Population);
