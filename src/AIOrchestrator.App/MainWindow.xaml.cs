using AIOrchestrator.Application;
using AIOrchestrator.Core.Approvals;
using AIOrchestrator.Core.Audit;
using Windows.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AIOrchestrator.App;

public sealed partial class MainWindow : Window
{
    private OrchestratorRuntime? _runtime;

    public MainWindow()
    {
        InitializeComponent();
        RootNavigation.SelectedItem = RootNavigation.MenuItems[0];
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await InitializeRuntimeAsync();
    }

    private async Task InitializeRuntimeAsync()
    {
        try
        {
            _runtime ??= OrchestratorRuntime.CreateForCurrentUser();
            _runtime.WaitResumeWorker?.Start();
            await RefreshApprovalsAsync();
        }
        catch (Exception exception)
        {
            ShowError("Runtime initialization failed", exception.Message);
        }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        if (_runtime is not null)
            await _runtime.DisposeAsync();
    }

    private void OnNavigationSelectionChanged(
        NavigationView sender,
        NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag?.ToString();
        OverviewPanel.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        ApprovalsPanel.Visibility = tag == "approvals" ? Visibility.Visible : Visibility.Collapsed;
        ProvidersPanel.Visibility = tag == "providers" ? Visibility.Visible : Visibility.Collapsed;
        AuditPanel.Visibility = tag == "audit" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "approvals") _ = RefreshApprovalsAsync();
        if (tag == "audit") _ = RefreshAuditAsync();
    }

    private void OnOpenApprovalsClick(object sender, RoutedEventArgs e) =>
        RootNavigation.SelectedItem = RootNavigation.MenuItems[1];

    private async void OnRefreshClick(object sender, RoutedEventArgs e) =>
        await RefreshApprovalsAsync();

    private async Task RefreshApprovalsAsync()
    {
        if (_runtime is null)
        {
            await InitializeRuntimeAsync();
            if (_runtime is null) return;
        }

        try
        {
            RefreshButton.IsEnabled = false;
            var pending = await _runtime.ApprovalInbox.GetPendingAsync(CancellationToken.None);
            ApprovalItems.Children.Clear();
            ApprovalCountText.Text = $"{pending.Count} pending";
            if (pending.Count == 0)
            {
                ApprovalItems.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 38, 41, 48)),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(20),
                    Child = new StackPanel
                    {
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock { Text = "You're all caught up", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                            new TextBlock { Text = "There are no pending actions requiring approval.", Opacity = 0.75 }
                        }
                    }
                });
                return;
            }
            foreach (var record in pending.OrderBy(item => item.ExpiresAt))
                ApprovalItems.Children.Add(CreateApprovalCard(record));
        }
        catch (Exception exception) { ShowError("Could not load approvals", exception.Message); }
        finally { RefreshButton.IsEnabled = true; }
    }

    private UIElement CreateApprovalCard(ApprovalRecord record)
    {
        var details = new StackPanel { Spacing = 8 };
        details.Children.Add(new TextBlock
        {
            Text = record.ActionKind?.ToString() ?? "Action requiring approval",
            FontSize = 17,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        details.Children.Add(new TextBlock { Text = record.Summary ?? "No summary supplied.", TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock { Text = $"Target: {record.Target ?? "Not specified"}", Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        details.Children.Add(new TextBlock
        {
            Text = $"Action fingerprint: {record.ActionHash}",
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap
        });
        details.Children.Add(new TextBlock { Text = $"Expires: {record.ExpiresAt.LocalDateTime:g}", Opacity = 0.65 });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var reject = new Button { Content = "Reject" };
        reject.Click += async (_, _) => await DecideAsync(record.ActionId, approve: false);
        var approve = new Button { Content = "Approve exact action" };
        approve.Click += async (_, _) => await DecideAsync(record.ActionId, approve: true);
        actions.Children.Add(reject);
        actions.Children.Add(approve);
        details.Children.Add(actions);
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 38, 41, 48)),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(20), Child = details
        };
    }

    private async Task DecideAsync(Guid actionId, bool approve)
    {
        if (_runtime is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = RootNavigation.XamlRoot,
            Title = approve ? "Approve this exact action?" : "Reject this action?",
            Content = approve
                ? "This records approval for the exact action fingerprint in the request. It does not approve future or modified actions."
                : "This permanently rejects the pending action. It cannot be re-approved.",
            PrimaryButtonText = approve ? "Approve" : "Reject",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            if (approve) await _runtime.ApprovalInbox.ApproveAsync(actionId, CancellationToken.None);
            else await _runtime.ApprovalInbox.RejectAsync(actionId, CancellationToken.None);
            StatusBar.Severity = InfoBarSeverity.Success;
            StatusBar.Title = approve ? "Approval recorded" : "Action rejected";
            StatusBar.Message = "The decision was saved to the local SQLite database.";
            StatusBar.IsOpen = true;
            await RefreshApprovalsAsync();
        }
        catch (Exception exception) { ShowError("Could not record decision", exception.Message); }
    }

    private async void OnAuditSearchClick(object sender, RoutedEventArgs e) =>
        await RefreshAuditAsync();

    private async Task RefreshAuditAsync()
    {
        if (_runtime is null)
        {
            await InitializeRuntimeAsync();
            if (_runtime is null) return;
        }
        try
        {
            var selected = AuditTypeFilter.SelectedItem as ComboBoxItem;
            var selectedType = selected?.Tag?.ToString();
            var eventType = selectedType switch
            {
                "Approval%" => "Approval%",
                "ProviderAccount%" => "ProviderAccount%",
                _ => null
            };
            var query = new AuditEventQuery(AuditSearchBox.Text, eventType, Limit: 200);
            var events = await _runtime.AuditEvents.QueryAsync(query, CancellationToken.None);
            AuditItems.Children.Clear();
            AuditCountText.Text = $"Showing {events.Count} events (maximum 200 per search)";
            if (events.Count == 0)
            {
                AuditItems.Children.Add(new TextBlock
                {
                    Text = "No audit events match this search.",
                    Opacity = 0.7, Margin = new Thickness(0, 8, 0, 0)
                });
                return;
            }
            foreach (var item in events)
                AuditItems.Children.Add(CreateAuditCard(item));
        }
        catch (Exception exception) { ShowError("Could not load audit history", exception.Message); }
    }

    private static UIElement CreateAuditCard(AuditEvent item)
    {
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(new TextBlock
        {
            Text = item.EventType,
            FontSize = 16,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock { Text = item.Summary, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock
        {
            Text = $"{item.EntityType} · {item.EntityId} · {item.OccurredAt.LocalDateTime:g}",
            FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap
        });
        return new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 38, 41, 48)),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16), Child = stack
        };
    }

    private void ShowError(string title, string message)
    {
        StatusBar.Severity = InfoBarSeverity.Error;
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.IsOpen = true;
    }
}
