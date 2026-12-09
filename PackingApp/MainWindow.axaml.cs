using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PackingApp.Storage;
using PackingLib;
using Rectangle = Avalonia.Controls.Shapes.Rectangle;

namespace PackingApp;

public partial class MainWindow : Window
{
    private const int GenerationsPerUpdate = 10;

    private readonly List<ServiceInfo> services = new List<ServiceInfo>();
    private readonly SavedTaskStore savedTasks = new SavedTaskStore(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PackingApp", "tasks.db"));

    private DistributedAlgorithm? algorithm;
    private OptimizationState? displayedState;
    private CancellationTokenSource? search;
    private bool isUsingDatabase;

    public MainWindow()
    {
        InitializeComponent();

        FieldCanvas.SizeChanged += (sender, e) => DrawBest();
        Closing += (sender, e) => search?.Cancel();

        services.Add(new ServiceInfo("127.0.0.1:5000"));
        ShowServices();
    }

    private async void Window_Opened(object? sender, EventArgs e)
    {
        await RunDatabaseOperationAsync(async () =>
        {
            await RefreshSavedTasksAsync(null);
            DatabaseText.Text = "";
        });
    }

    private async void StartButton_Click(object? sender, RoutedEventArgs e)
    {
        int count1 = (int)(Count1Box.Value ?? 0);
        int count2 = (int)(Count2Box.Value ?? 0);
        int count3 = (int)(Count3Box.Value ?? 0);
        int populationSize = (int)(PopulationBox.Value ?? 500);
        double mutationProbability = (double)(MutationBox.Value ?? 0.1m);

        if (count1 + count2 + count3 == 0)
        {
            StatusText.Text = "Нужен хотя бы один квадрат";
            return;
        }

        OptimizationParameters parameters = new OptimizationParameters(count1, count2, count3, populationSize, mutationProbability);
        await RunSearchAsync(new DistributedAlgorithm(parameters, services), parameters);
    }

    private async void ContinueButton_Click(object? sender, RoutedEventArgs e)
    {
        if (algorithm != null && displayedState != null)
        {
            ApplyParameters(displayedState.Parameters);
            await RunSearchAsync(algorithm);
        }
    }

    private async Task RunSearchAsync(DistributedAlgorithm ga, OptimizationParameters? newParameters = null)
    {
        if (services.Count == 0)
        {
            StatusText.Text = "Добавьте хотя бы один вычислительный сервис";
            return;
        }

        foreach (ServiceInfo service in services)
        {
            service.IsWorking = true;
            service.Error = "";
        }
        ShowServices();

        using CancellationTokenSource cancellation = new CancellationTokenSource();
        search = cancellation;
        StatusText.Text = "Идёт поиск...";

        try
        {
            if (newParameters != null)
            {
                algorithm = null;
                UpdateTotalArea(newParameters);
                ShowAlgorithmState();
                await Task.Run(ga.CreatePopulationAsync);
                algorithm = ga;
            }
            ShowAlgorithmState();

            while (!cancellation.IsCancellationRequested)
            {
                await Task.Run(async () =>
                {
                    for (int i = 0; i < GenerationsPerUpdate && !cancellation.IsCancellationRequested; i++)
                        await ga.NextGenerationAsync();
                });
                ShowAlgorithmState();
                ShowServices();
            }

            StatusText.Text = "Поиск остановлен. Показано лучшее найденное решение";
        }
        catch (NoServicesException)
        {
            ShowAlgorithmState();
            if (algorithm == null)
                StatusText.Text = "Поиск не начат: нет доступных вычислительных сервисов";
            else
                StatusText.Text = "Поиск прерван: нет доступных вычислительных сервисов. Показано лучшее найденное решение";
        }
        finally
        {
            search = null;
            ShowServices();
            UpdateControls();
        }
    }

    private void StopButton_Click(object? sender, RoutedEventArgs e)
    {
        search?.Cancel();
        StatusText.Text = "Остановка после текущего поколения...";
        UpdateControls();
    }

    private async void SaveTaskButton_Click(object? sender, RoutedEventArgs e)
    {
        if (displayedState is not OptimizationState state)
            return;

        string name = (TaskNameBox.Text ?? "").Trim();
        if (name.Length == 0)
        {
            DatabaseText.Text = "Введите имя задачи";
            return;
        }

        await RunDatabaseOperationAsync(async () =>
        {
            if (!await Task.Run(() => savedTasks.TrySave(name, state)))
            {
                DatabaseText.Text = "Задача с таким именем уже существует";
                return;
            }

            TaskNameBox.Clear();
            DatabaseText.Text = $"Сохранено поколение {state.Generation}";
            await RefreshSavedTasksAsync(name);
        });
    }

    private async void LoadTaskButton_Click(object? sender, RoutedEventArgs e)
    {
        if (SavedTasksList.SelectedItem is not string name)
            return;

        await RunDatabaseOperationAsync(async () =>
        {
            OptimizationState state = await Task.Run(() => savedTasks.Load(name));
            algorithm = new DistributedAlgorithm(state, services);
            ApplyParameters(state.Parameters);
            ShowAlgorithmState();
            StatusText.Text = "Задача загружена. Нажмите «Продолжить», чтобы возобновить поиск";
            DatabaseText.Text = $"Загружено поколение {state.Generation}";
        });
    }

    private void SavedTasksList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateControls();
    }

    private async Task RefreshSavedTasksAsync(string? selectedName)
    {
        SavedTasksList.ItemsSource = await Task.Run(savedTasks.ListNames);
        SavedTasksList.SelectedItem = selectedName;
    }

    private async Task RunDatabaseOperationAsync(Func<Task> operation)
    {
        isUsingDatabase = true;
        DatabaseText.Text = "Работа с базой данных...";
        UpdateControls();

        try
        {
            await operation();
        }
        catch (Exception e) when (e is SqliteException or DbUpdateException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DatabaseText.Text = "Ошибка базы данных: " + e.GetBaseException().Message;
        }
        finally
        {
            isUsingDatabase = false;
            UpdateControls();
        }
    }

    private void AddServiceButton_Click(object? sender, RoutedEventArgs e)
    {
        string ipText = (IpBox.Text ?? "").Trim();
        if (!IPAddress.TryParse(ipText, out IPAddress? ip))
        {
            ServicesText.Text = "Неверный IP-адрес";
            return;
        }

        if (PortBox.Value == null)
        {
            ServicesText.Text = "Не задан порт";
            return;
        }
        int port = (int)PortBox.Value;

        string address = new IPEndPoint(ip, port).ToString();

        foreach (ServiceInfo service in services)
        {
            if (service.Address == address)
            {
                ServicesText.Text = "Такой сервис уже есть в списке";
                return;
            }
        }

        services.Add(new ServiceInfo(address));
        ShowServices();
    }

    private void RemoveServiceButton_Click(object? sender, RoutedEventArgs e)
    {
        int index = ServicesList.SelectedIndex;
        if (index < 0)
        {
            ServicesText.Text = "Выберите сервис в списке";
            return;
        }

        services.RemoveAt(index);
        ShowServices();
    }

    private void UpdateControls()
    {
        bool isRunning = search != null;
        StartButton.IsEnabled = !isRunning && !isUsingDatabase;
        StopButton.IsEnabled = search is { IsCancellationRequested: false };
        ContinueButton.IsEnabled = StartButton.IsEnabled && displayedState != null;
        Count1Box.IsEnabled = StartButton.IsEnabled;
        Count2Box.IsEnabled = StartButton.IsEnabled;
        Count3Box.IsEnabled = StartButton.IsEnabled;
        PopulationBox.IsEnabled = StartButton.IsEnabled;
        MutationBox.IsEnabled = StartButton.IsEnabled;
        AddServiceButton.IsEnabled = !isRunning;
        RemoveServiceButton.IsEnabled = !isRunning;
        SaveTaskButton.IsEnabled = !isUsingDatabase && displayedState != null;
        LoadTaskButton.IsEnabled = !isRunning && !isUsingDatabase && SavedTasksList.SelectedItem is string;
    }

    private void ShowServices()
    {
        List<string> lines = new List<string>();
        string errors = "";

        foreach (ServiceInfo service in services)
        {
            if (service.IsWorking)
            {
                lines.Add(service.Address);
            }
            else
            {
                lines.Add(service.Address + " - ошибка");
                errors += service.Address + ": " + service.Error + "\n";
            }
        }

        ServicesList.ItemsSource = lines;
        ServicesText.Text = errors;
    }

    private void UpdateTotalArea(OptimizationParameters parameters)
    {
        TotalText.Text = "Сумма площадей квадратов: " + (parameters.Count1 + 4 * parameters.Count2 + 9 * parameters.Count3);
    }

    private void ApplyParameters(OptimizationParameters parameters)
    {
        Count1Box.Value = parameters.Count1;
        Count2Box.Value = parameters.Count2;
        Count3Box.Value = parameters.Count3;
        PopulationBox.Value = parameters.PopulationSize;
        MutationBox.Value = (decimal)parameters.MutationProbability;
        UpdateTotalArea(parameters);
    }

    private void ShowAlgorithmState()
    {
        displayedState = algorithm?.CaptureState();
        if (algorithm != null && displayedState != null)
        {
            Individual best = displayedState.Population[0];
            algorithm.GetBounds(best, out int minX, out int minY, out int maxX, out int maxY);

            GenerationText.Text = "Поколение: " + displayedState.Generation;
            AreaText.Text = "Площадь: " + best.Area + " (" + (maxX - minX) + " × " + (maxY - minY) + ")";
        }
        else
        {
            GenerationText.Text = "";
            AreaText.Text = "";
        }
        DrawBest();
        UpdateControls();
    }

    private void DrawBest()
    {
        FieldCanvas.Children.Clear();
        if (algorithm == null || displayedState == null)
            return;

        Individual best = displayedState.Population[0];
        int[] sizes = algorithm.Sizes;
        algorithm.GetBounds(best, out int minX, out int minY, out int maxX, out int maxY);
        int width = maxX - minX;
        int height = maxY - minY;

        double margin = 20;
        double scale = Math.Min((FieldCanvas.Bounds.Width - 2 * margin) / width,
                                (FieldCanvas.Bounds.Height - 2 * margin) / height);
        if (scale <= 0)
            return;

        double offsetX = (FieldCanvas.Bounds.Width - width * scale) / 2;
        double offsetY = (FieldCanvas.Bounds.Height - height * scale) / 2;

        AddRectangle(offsetX, offsetY, width * scale, height * scale, "#F0F0F0", "#808080");

        for (int i = 0; i < sizes.Length; i++)
        {
            string fill = "#DAE8FC", stroke = "#6C8EBF";
            if (sizes[i] == 2) { fill = "#D5E8D4"; stroke = "#82B366"; }
            if (sizes[i] == 3) { fill = "#FFE6CC"; stroke = "#D79B00"; }

            double left = offsetX + (best.X[i] - minX) * scale;
            double top = offsetY + (maxY - best.Y[i] - sizes[i]) * scale;
            AddRectangle(left, top, sizes[i] * scale, sizes[i] * scale, fill, stroke);
        }
    }

    private void AddRectangle(double left, double top, double width, double height, string fill, string stroke)
    {
        Rectangle rectangle = new Rectangle
        {
            Width = width,
            Height = height,
            Fill = Brush.Parse(fill),
            Stroke = Brush.Parse(stroke),
            StrokeThickness = 1
        };
        Canvas.SetLeft(rectangle, left);
        Canvas.SetTop(rectangle, top);
        FieldCanvas.Children.Add(rectangle);
    }
}
