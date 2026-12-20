using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Localisation;
using osu.Framework.Platform;
using osu.Framework.Screens;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osu.Game.Overlays.Dialog;
using osu.Game.Overlays.Settings;
using osu.Game.Screens;
using OsuWasm.Core.Interop;
using OsuWasm.Core.Platform;
using osuTK;

namespace OsuWasm.Core.Screens;

/// <summary>
/// Subsection added to <c>MaintenanceSection</c> to open <see cref="FileExplorerScreen"/>.
/// </summary>
public partial class FileExplorerSettingsSubsection : SettingsSubsection
{
    protected override LocalisableString Header => "File Explorer";

    [BackgroundDependencyLoader(true)]
    private void load(IPerformFromScreenRunner? performer)
    {
        Children = new Drawable[]
        {
            new SettingsButtonV2
            {
                Text = "Open file explorer...",
                TooltipText = "Browse, add, download, and delete files in storage",
                Keywords = new[] { "file", "explorer", "storage", "files", "download", "upload", "add", "delete" },
                Action = () => performer?.PerformFromScreen(menu => menu.Push(new FileExplorerScreen())),
            }
        };
    }
}

/// <summary>
/// In-game file explorer modeled on <c>FileImportScreen</c> allowing users to browse,
/// add (upload), download, and delete files in browser storage.
/// </summary>
public partial class FileExplorerScreen : OsuScreen
{
    public override bool HideOverlaysOnEnter => true;

    private OsuFileSelector fileSelector = null!;
    private Container contentContainer = null!;
    private TextFlowContainer currentFileText = null!;
    private TextFlowContainer statusText = null!;

    private RoundedButton addFilesButton = null!;
    private RoundedButton downloadButton = null!;
    private RoundedButton deleteButton = null!;

    private const float duration = 300;
    private const float button_height = 46;
    private const float button_vertical_margin = 12;

    private bool isBusy;

    [Resolved]
    private Storage storage { get; set; } = null!;

    [Resolved(CanBeNull = true)]
    private IDialogOverlay? dialogOverlay { get; set; }

    [Cached]
    private OverlayColourProvider colourProvider = new(OverlayColourScheme.Purple);

    [BackgroundDependencyLoader(true)]
    private void load()
    {
        string initialDir = storage.GetFullPath(string.Empty);
        if (string.IsNullOrWhiteSpace(initialDir) || !Directory.Exists(initialDir))
            initialDir = "/wasm-storage";

        float bottomButtonsSpace = button_height * 3 + button_vertical_margin * 4;

        InternalChild = contentContainer = new Container
        {
            Masking = true,
            CornerRadius = 10,
            RelativeSizeAxes = Axes.Both,
            Anchor = Anchor.Centre,
            Origin = Anchor.Centre,
            Size = new Vector2(0.9f, 0.8f),
            Children = new Drawable[]
            {
                fileSelector = new OsuFileSelector(initialPath: initialDir)
                {
                    RelativeSizeAxes = Axes.Both,
                    Width = 0.65f,
                },
                new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Width = 0.35f,
                    Anchor = Anchor.TopRight,
                    Origin = Anchor.TopRight,
                    Children = new Drawable[]
                    {
                        new Box
                        {
                            Colour = colourProvider.Background4,
                            RelativeSizeAxes = Axes.Both,
                        },
                        new Container
                        {
                            RelativeSizeAxes = Axes.Both,
                            Padding = new MarginPadding { Horizontal = 16, Top = 16, Bottom = bottomButtonsSpace },
                            Child = new OsuScrollContainer
                            {
                                RelativeSizeAxes = Axes.Both,
                                Anchor = Anchor.TopCentre,
                                Origin = Anchor.TopCentre,
                                Child = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 12),
                                    Anchor = Anchor.Centre,
                                    Origin = Anchor.Centre,
                                    Children = new Drawable[]
                                    {
                                        currentFileText = new TextFlowContainer(t => t.Font = OsuFont.Default.With(size: 26))
                                        {
                                            AutoSizeAxes = Axes.Y,
                                            RelativeSizeAxes = Axes.X,
                                            Anchor = Anchor.TopCentre,
                                            Origin = Anchor.TopCentre,
                                            TextAnchor = Anchor.Centre,
                                        },
                                        statusText = new TextFlowContainer(t =>
                                        {
                                            t.Font = OsuFont.Default.With(size: 15);
                                            t.Colour = colourProvider.Content2;
                                        })
                                        {
                                            AutoSizeAxes = Axes.Y,
                                            RelativeSizeAxes = Axes.X,
                                            Anchor = Anchor.TopCentre,
                                            Origin = Anchor.TopCentre,
                                            TextAnchor = Anchor.Centre,
                                        },
                                    },
                                },
                                ScrollContent =
                                {
                                    Anchor = Anchor.Centre,
                                    Origin = Anchor.Centre,
                                },
                            },
                        },
                        addFilesButton = new RoundedButton
                        {
                            Text = "Add files...",
                            TooltipText = "Upload files from your computer into the current folder",
                            Anchor = Anchor.BottomCentre,
                            Origin = Anchor.BottomCentre,
                            RelativeSizeAxes = Axes.X,
                            Height = button_height,
                            Width = 0.9f,
                            Margin = new MarginPadding { Bottom = button_height * 2 + button_vertical_margin * 3 },
                            Action = startAddFiles,
                        },
                        downloadButton = new RoundedButton
                        {
                            Text = "Download file",
                            TooltipText = "Download the selected file to your computer",
                            Anchor = Anchor.BottomCentre,
                            Origin = Anchor.BottomCentre,
                            RelativeSizeAxes = Axes.X,
                            Height = button_height,
                            Width = 0.9f,
                            Margin = new MarginPadding { Bottom = button_height + button_vertical_margin * 2 },
                            Action = () => downloadSelectedFile(fileSelector.CurrentFile.Value),
                        },
                        deleteButton = new RoundedButton
                        {
                            Text = "Delete file",
                            TooltipText = "Permanently delete the selected file",
                            Anchor = Anchor.BottomCentre,
                            Origin = Anchor.BottomCentre,
                            RelativeSizeAxes = Axes.X,
                            Height = button_height,
                            Width = 0.9f,
                            BackgroundColour = Colour4.FromHex("c93b3b"),
                            Margin = new MarginPadding { Vertical = button_vertical_margin },
                            Action = () => requestDeleteSelectedFile(fileSelector.CurrentFile.Value),
                        },
                    },
                },
            },
        };

        fileSelector.CurrentFile.BindValueChanged(fileChanged, true);
        fileSelector.CurrentPath.BindValueChanged(directoryChanged, true);
    }

    public override void OnEntering(ScreenTransitionEvent e)
    {
        base.OnEntering(e);

        contentContainer.ScaleTo(0.95f).ScaleTo(1, duration, Easing.OutQuint);
        this.FadeInFromZero(duration);
    }

    public override bool OnExiting(ScreenExitEvent e)
    {
        contentContainer.ScaleTo(0.95f, duration, Easing.OutQuint);
        this.FadeOut(duration, Easing.OutQuint);

        return base.OnExiting(e);
    }

    private void directoryChanged(ValueChangedEvent<DirectoryInfo> directoryChangedEvent)
    {
        fileSelector.CurrentFile.Value = null;
        updateButtonStates();
    }

    private void fileChanged(ValueChangedEvent<FileInfo> selectedFile)
    {
        var file = selectedFile.NewValue;
        currentFileText.Clear();

        if (file != null && file.Exists)
        {
            currentFileText.AddText(file.Name);
            currentFileText.NewLine();
            currentFileText.AddText(
                $"{formatBytes(file.Length)}\n{file.FullName}",
                t =>
                {
                    t.Font = OsuFont.Default.With(size: 16);
                    t.Colour = colourProvider.Content2;
                });
        }
        else
        {
            currentFileText.AddText("Select a file");
        }

        updateButtonStates();
    }

    private void updateButtonStates()
    {
        var dir = fileSelector.CurrentPath.Value;
        var file = fileSelector.CurrentFile.Value;

        addFilesButton.Enabled.Value = !isBusy && dir != null && dir.Exists;
        downloadButton.Enabled.Value = !isBusy && file != null && file.Exists;
        deleteButton.Enabled.Value = !isBusy && file != null && file.Exists;
    }

    private void setStatus(string message)
    {
        statusText.Clear();
        if (!string.IsNullOrEmpty(message))
            statusText.AddText(message);
    }

    private void startAddFiles()
    {
        var targetDir = fileSelector.CurrentPath.Value;
        if (isBusy || targetDir == null || !targetDir.Exists)
            return;

        string dirFullPath = targetDir.FullName;
        isBusy = true;
        updateButtonStates();
        setStatus("Opening file picker...");

        _ = Task.Run(async () =>
        {
            int addedCount = 0;
            string? errorMessage = null;

            try
            {
                var picked = await pickFilesFromBrowserAsync().ConfigureAwait(false);
                foreach (var (name, bytes) in picked)
                {
                    string safeName = Path.GetFileName(name);
                    if (string.IsNullOrWhiteSpace(safeName))
                        continue;

                    string destPath = Path.Combine(dirFullPath, safeName);
                    File.WriteAllBytes(destPath, bytes);
                    WasmPersistence.NotifyFileWritten(destPath);
                    addedCount++;
                }
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
            }

            Schedule(() =>
            {
                isBusy = false;
                if (errorMessage != null)
                {
                    setStatus($"Add failed: {errorMessage}");
                }
                else if (addedCount > 0)
                {
                    fileSelector.CurrentPath.TriggerChange();
                    setStatus($"Added {addedCount} file(s).");
                }
                else
                {
                    setStatus("No files selected.");
                }
                updateButtonStates();
            });
        });
    }

    private static async Task<List<(string Name, byte[] Bytes)>> pickFilesFromBrowserAsync()
    {
        var result = new List<(string Name, byte[] Bytes)>();
        if (!OperatingSystem.IsBrowser())
            return result;

        var countTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        WasmMainThread.Post(() =>
        {
            try
            {
                FeatureBridge.PickLocalFilesAsync().ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        countTcs.TrySetException(t.Exception!.InnerExceptions);
                    else if (t.IsCanceled)
                        countTcs.TrySetCanceled();
                    else
                        countTcs.TrySetResult(t.Result);
                }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                countTcs.TrySetException(ex);
            }
        });

        int count = await countTcs.Task.ConfigureAwait(false);
        if (count <= 0)
            return result;

        WasmMainThread.Invoke(() =>
        {
            try
            {
                for (int i = 0; i < count; i++)
                {
                    string name = FeatureBridge.GetPickedFileName(i);
                    int size = FeatureBridge.GetPickedFileSize(i);
                    byte[] data = size > 0 ? new byte[size] : Array.Empty<byte>();
                    if (size > 0)
                        FeatureBridge.CopyPickedFileBytes(i, data.AsSpan());
                    result.Add((name, data));
                }
            }
            finally
            {
                FeatureBridge.ClearPickedFiles();
            }
        });

        return result;
    }

    private void downloadSelectedFile(FileInfo? file)
    {
        if (isBusy || file == null || !file.Exists)
            return;

        try
        {
            byte[] bytes = File.ReadAllBytes(file.FullName);
            string filename = file.Name;
            WasmMainThread.Post(() => FeatureBridge.DownloadFile(filename, bytes.AsSpan()));
            setStatus($"Downloading {filename}...");
        }
        catch (Exception ex)
        {
            setStatus($"Download failed: {ex.Message}");
        }
    }

    private void requestDeleteSelectedFile(FileInfo? file)
    {
        if (isBusy || file == null || !file.Exists)
            return;

        if (dialogOverlay != null)
            dialogOverlay.Push(new DeleteFileConfirmDialog(file.Name, () => performDelete(file)));
        else
            performDelete(file);
    }

    private void performDelete(FileInfo file)
    {
        try
        {
            string fullPath = file.FullName;
            string name = file.Name;
            File.Delete(fullPath);
            WasmPersistence.NotifyFileDeleted(fullPath);

            fileSelector.CurrentFile.Value = null;
            fileSelector.CurrentPath.TriggerChange();
            setStatus($"Deleted {name}.");
        }
        catch (Exception ex)
        {
            setStatus($"Delete failed: {ex.Message}");
        }

        updateButtonStates();
    }

    private static string formatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private sealed partial class DeleteFileConfirmDialog : PopupDialog
    {
        public DeleteFileConfirmDialog(string filename, Action onConfirm)
        {
            HeaderText = "Delete file?";
            BodyText = $"Are you sure you want to permanently delete \"{filename}\"?";
            Icon = FontAwesome.Solid.Trash;

            Buttons = new PopupDialogButton[]
            {
                new PopupDialogDangerousButton
                {
                    Text = "Delete",
                    Action = onConfirm,
                },
                new PopupDialogCancelButton
                {
                    Text = "Cancel",
                },
            };
        }
    }
}
