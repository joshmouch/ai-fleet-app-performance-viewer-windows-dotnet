using Microsoft.Playwright;
using static CheckProcess;
using static Microsoft.Playwright.Assertions;

internal static class ViewerControlsCheck
{
    public static async Task RunAsync(Uri url, string output)
    {
        if (!url.IsLoopback) throw new ArgumentException("Use the local viewer's loopback address.");
        Directory.CreateDirectory(output);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            ExecutablePath = Environment.GetEnvironmentVariable("VIEWER_TEST_BROWSER_EXECUTABLE"),
            Channel = Environment.GetEnvironmentVariable("VIEWER_TEST_BROWSER_CHANNEL")
        });
        await using var context = await browser.NewContextAsync(new() { ViewportSize = new() { Width = 960, Height = 840 } });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await page.GotoAsync(url.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        var toolbar = page.GetByRole(AriaRole.Group, new() { Name = "Show resources" });
        await Expect(toolbar.GetByRole(AriaRole.Button, new() { Name = "CPU", Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
        await toolbar.GetByRole(AriaRole.Button, new() { Name = "Disk", Exact = true }).ClickAsync();
        var disk = page.GetByRole(AriaRole.Region, new() { Name = "Disk", Exact = true });
        var cpu = page.GetByRole(AriaRole.Region, new() { Name = "CPU", Exact = true });
        var face = disk.Locator(".resource-overview > .resource-card-face");
        await Expect(face.GetByRole(AriaRole.Button, new() { Name = "Hide graph" })).ToBeVisibleAsync(new() { Timeout = 30000 });
        await Expect(face.GetByRole(AriaRole.Button, new() { Name = "Latest capture" })).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(face.Locator(".resource-plot svg")).ToBeVisibleAsync(new() { Timeout = 35000 });
        foreach (var pane in new[] { cpu, disk })
            Assert(await pane.EvaluateAsync<bool>("pane => [pane, ...pane.querySelectorAll('.resource-overview, .resource-card-face, .resource-chart, .resource-dock')].every(e => e.clientWidth + 2 >= e.scrollWidth)"),
                "the split-screen pane has no horizontal overflow");
        await Screenshot("after-half-screen.png");
        float expanded = (await face.BoundingBoxAsync())!.Height;
        await face.GetByRole(AriaRole.Button, new() { Name = "Latest capture" }).ClickAsync();
        await Expect(face.GetByRole(AriaRole.Table, new() { Name = "Captured disk I/O by workload in MiB per second" })).ToBeVisibleAsync();
        await Expect(face.Locator(".resource-plot")).ToBeVisibleAsync();
        Assert(await face.EvaluateAsync<bool>("e => e.clientWidth + 2 >= e.scrollWidth"), "latest capture does not widen the pane");
        await face.GetByRole(AriaRole.Button, new() { Name = "Latest capture" }).ClickAsync();
        await face.GetByRole(AriaRole.Button, new() { Name = "Hide graph" }).ClickAsync();
        await face.GetByRole(AriaRole.Button, new() { Name = "Hide metrics" }).ClickAsync();
        await Expect(face.Locator(".resource-chart")).ToHaveCountAsync(0);
        Assert((await face.BoundingBoxAsync())!.Height < expanded, "hidden overview content leaves no blank space");
        await face.GetByRole(AriaRole.Button, new() { Name = "Show graph" }).ClickAsync();
        await face.GetByRole(AriaRole.Button, new() { Name = "Show metrics" }).ClickAsync();
        var order = face.GetByRole(AriaRole.Button, new() { Name = "Cycle card sort order" });
        foreach (var (label, next) in new[] { ("Busiest descendant", "name."), ("Name", "highest card activity."), ("Highest card activity", "busiest descendant.") })
        {
            await order.ClickAsync();
            await Expect(order).ToHaveAttributeAsync("title", $"Card order: {label}. Switch to {next}");
        }
        var settings = page.GetByRole(AriaRole.Button, new() { Name = "View settings" });
        await settings.ClickAsync();
        await page.GetByLabel("Disk card activity").SelectOptionAsync("WriteIo");
        await settings.ClickAsync();
        var card = disk.Locator(".resource-card:not(.resource-overview)").First;
        await Expect(card).ToBeVisibleAsync();
        await card.Locator(":scope > .resource-card-face .resource-name").ClickAsync();
        var metric = card.Locator(":scope > .resource-card-face select.card-metric-picker");
        await Expect(metric).ToBeVisibleAsync();
        await metric.SelectOptionAsync("ReadIo");
        await Expect(metric).ToHaveValueAsync("ReadIo");
        var table = disk.GetByRole(AriaRole.Table, new() { Name = "Path rankings" });
        await Expect(table).ToBeVisibleAsync(new() { Timeout = 30000 });
        var grip = table.GetByRole(AriaRole.Button, new() { Name = "Resize Process", Exact = true });
        float initial = (await grip.Locator("..").BoundingBoxAsync())!.Width;
        await grip.FocusAsync();
        await grip.PressAsync("ArrowRight");
        var bounds = (await grip.BoundingBoxAsync())!;
        float x = bounds.X + bounds.Width / 2, y = bounds.Y + bounds.Height / 2;
        await page.Mouse.MoveAsync(x, y);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(x + 40, y, new() { Steps = 4 });
        await page.Mouse.UpAsync();
        float changed = (await grip.Locator("..").BoundingBoxAsync())!.Width;
        Assert(changed > initial + 15, "keyboard and pointer resizing change the column");
        var menu = disk.Locator(".ranking-columns-bar summary").Last;
        await menu.ClickAsync();
        await disk.GetByRole(AriaRole.Checkbox, new() { Name = "Folder", Exact = true }).UncheckAsync();
        await Expect(table.GetByRole(AriaRole.Columnheader, new() { Name = "Folder", Exact = true })).ToHaveCountAsync(0);
        await menu.ClickAsync();
        await Screenshot("after-columns.png");
        await page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Expect(table).ToBeVisibleAsync(new() { Timeout = 30000 });
        await Expect(table.GetByRole(AriaRole.Columnheader, new() { Name = "Folder", Exact = true })).ToHaveCountAsync(0);
        Assert(Math.Abs((await grip.Locator("..").BoundingBoxAsync())!.Width - changed) < 3, "column width persists across reload");
        await menu.ClickAsync();
        await disk.GetByRole(AriaRole.Button, new() { Name = "Reset columns" }).ClickAsync();
        await Expect(table.Locator("th[data-column='text-2']")).ToBeVisibleAsync();
        await menu.ClickAsync();
        await toolbar.GetByRole(AriaRole.Button, new() { Name = "Validation" }).ClickAsync();
        var providers = page.GetByRole(AriaRole.Group, new() { Name = "Validation providers" });
        foreach (string group in new[] { "Task Manager", "Resource Monitor", "ClickStack" })
            await Expect(providers.GetByRole(AriaRole.Group, new() { Name = group, Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator(".validation-pane")).ToHaveCountAsync(0);
        var task = providers.GetByRole(AriaRole.Button, new() { Name = "Task Manager - Details" });
        await task.ClickAsync();
        await Expect(page.Locator(".validation-pane")).ToHaveCountAsync(1);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Close Task Manager - Details" })).ToBeVisibleAsync();
        var clickstack = providers.GetByRole(AriaRole.Button, new() { Name = "ClickStack - Host CPU" });
        await clickstack.ClickAsync();
        await Expect(page.Locator(".validation-pane")).ToHaveCountAsync(2);
        await Expect(page.Locator(".validation-pane").Nth(1).Locator("[role=status]").First).ToBeVisibleAsync(new() { Timeout = 18000 });
        await Screenshot("after-validation.png");
        await clickstack.ClickAsync();
        await task.ClickAsync();
        await Expect(page.Locator(".validation-pane")).ToHaveCountAsync(0);
        Assert(errors.Count == 0, string.Join("\n", errors));
        Console.WriteLine("Passed split-screen overflow, capture visibility, card order, column persistence, and validation toggles.");

        Task Screenshot(string name) => page.ScreenshotAsync(new() { Path = Path.Combine(output, name) });
    }
}
