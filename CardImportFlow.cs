using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using static CharaLib.CharaStyle;

namespace CharaLib;

internal sealed class CardImportFlow : Node
{
    private readonly NMainMenu _menu;
    private readonly FileDialog _picker;
    private bool _reading;
    private bool _importing;

    internal CardImportFlow(NMainMenu menu)
    {
        _menu = menu;
        Name = "CardImportFlow";
        _picker = new FileDialog
        {
            Name = "CharacterCardFile",
            Visible = false,
            Title = Local("选择 PNG 角色卡", "Choose a PNG character card"),
            ModeOverridesTitle = false,
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenFile,
            DisplayMode = FileDialog.DisplayModeEnum.List,
            Filters = [Local("*.png ; PNG 角色卡", "*.png ; PNG character cards")],
            FolderCreationEnabled = false,
            FavoritesEnabled = false,
            RecentListEnabled = false,
            Theme = CharaStyle.Theme,
            Exclusive = true,
            Transient = true
        };
        menu.AddChild(_picker);
        CharaDialog.AddBackdrop(menu, _picker);
        var pickerPanel = Plate(Background, Border, SurfaceRadius, 26, 20);
        pickerPanel.CornerRadiusTopLeft = 0;
        pickerPanel.CornerRadiusTopRight = 0;
        _picker.AddThemeStyleboxOverride("panel", pickerPanel);
        _picker.OkButtonText = Local("打开角色卡", "Open card");
        _picker.CancelButtonText = Local("取消", "Cancel");
        _picker.GetOkButton().ThemeTypeVariation = "CharaPrimaryButton";
        _picker.GetOkButton().CustomMinimumSize = new Vector2(140, ControlHeight);
        _picker.GetCancelButton().CustomMinimumSize = new Vector2(110, ControlHeight);
        var downloads = OS.GetSystemDir(OS.SystemDir.Downloads);
        if (Directory.Exists(downloads)) _picker.CurrentDir = downloads;
        _picker.AboutToPopup += LocalizePicker;
        _picker.WindowInput += inputEvent =>
        {
            if (!CharaDialog.HandleBack(inputEvent, _picker.Hide)) return;
            _picker.SetInputAsHandled();
        };
        _picker.FileSelected += path =>
        {
            _picker.Hide();
            StartRead(path);
        };
    }

    internal bool InScope => IsInstanceValid(this) && IsInsideTree() && !RunManager.Instance.IsInProgress &&
        (!_menu.SubmenuStack.SubmenusOpen || MainMenu.ActiveBook(_menu) != null);

    internal void OpenPicker()
    {
        if (!InScope || _reading || _importing || CharaDialog.AnyOpen(_menu)) return;
        _picker.PopupCenteredClamped(new Vector2I(1010, 660), .88f);
    }

    internal bool HandleDrop(string[] files)
    {
        if (!InScope || files.Length != 1 || !files[0].EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
        if (_picker.Visible) _picker.Hide();
        StartRead(files[0]);
        return true;
    }

    private void LocalizePicker()
    {
        foreach (var label in _picker.GetVBox().FindChildren("*", "Label", owned: false).OfType<Label>())
            label.Text = label.Text switch
            {
                "Path:" => Local("路径", "Path:"),
                "Directories & Files:" => Local("文件夹和文件", "Directories & Files:"),
                "File:" => Local("文件", "File:"),
                _ => label.Text
            };
    }

    private async void StartRead(string path)
    {
        if (!InScope || _reading || _importing || CharaDialog.AnyOpen(_menu)) return;
        _reading = true;
        CharaDialog? progress = null;
        bool cancelled = false;
        try
        {
            progress = Progress("ReadCharacterCard", Local("读取角色卡", "Reading character card"),
                Local("正在检查图片和角色包。", "Checking the image and its character package."), canCancel: true);
            progress.Dismissed += () => cancelled = true;
            var card = await Task.Run(() => CharacterCard.Read(path, verifyCover: true));
            if (cancelled || !InScope) return;
            progress.Dismiss();
            ShowTrust(card);
        }
        catch (Exception error)
        {
            if (cancelled || !InScope) return;
            progress?.Dismiss();
            ShowFailure(Local("无法读取角色卡", "Couldn't read the card"), error);
        }
        finally
        {
            if (IsInstanceValid(progress)) progress!.Dismiss();
            _reading = false;
        }
    }

    private void ShowTrust(CharacterCard card)
    {
        var update = RuntimeCards.IsUpdate(card);
        var titleText = GameCompatibility.Workshop ? Local("收藏角色预览？", "Save character preview?")
            : update ? Local("信任这个角色更新？", "Trust this character update?")
            : Local("信任这个角色包？", "Trust this character package?");
        var action = GameCompatibility.Workshop ? Local("收藏预览", "Save preview")
            : update ? Local("信任并安排更新", "Trust and queue update") : Local("信任并导入", "Trust and import");
        var dialog = new CharaDialog("CharacterCardTrust", titleText, action, () => Activate(card, update));
        var filename = card.Filename;
        var author = string.IsNullOrWhiteSpace(card.Manifest.author) ? Local("未填写", "Unspecified") : card.Manifest.author;
        var title = Text(card.DisplayName, 30, Ink);
        title.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        dialog.Content.AddChild(title);
        dialog.AddMessage(Local($"文件  {filename}\n模组 ID  {card.Id}\n版本  {card.Manifest.version}\n清单作者  {author}",
            $"File  {filename}\nMod ID  {card.Id}\nVersion  {card.Manifest.version}\nManifest author  {author}"), Muted);
        dialog.AddMessage(GameCompatibility.Workshop
            ? Local("工坊版仅保存封面和预览。启用对应的角色模组后，卡册会自动为角色使用这张封面。",
                "The Workshop edition saves only the cover and preview. Enable the matching character mod to use this cover in the album.")
            : update
            ? Local("此包包含 C# 代码。重启后在单人模式选用角色时才会尝试更新。归档卡片、未结束的模组存档或其他游戏进程会让更新继续等待。",
                "This package contains C# code. The update is tried when you select the role in single-player after a restart. Archived cards, unfinished modded runs, and other game sessions defer it.")
            : Local("此角色含 C# 代码。确认时只收藏卡片，选用这个角色后才会执行代码。",
                "This package contains C# code. Import saves the card. The code runs when the role is put into play."));
        dialog.ShowWithin(_menu, new Vector2I(780, 500));
    }

    private async void Activate(CharacterCard card, bool update)
    {
        if (!InScope || _importing) return;
        _importing = true;
        CharaDialog? progress = null;
        try
        {
            progress = update
                ? Progress("ActivateCharacterCard", Local("准备角色更新", "Preparing character update"),
                    Local("正在保存新版角色包。", "Saving the new character package."), canCancel: false)
                : Progress("ActivateCharacterCard", Local("收藏角色卡", "Saving character card"),
                    GameCompatibility.Workshop ? Local("正在保存封面和预览。", "Saving the cover and preview.")
                        : Local("正在保存封面与角色包。", "Saving the cover and character package."), canCancel: false);
            var tree = GetTree();
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!InScope) return;
            if (update)
            {
                RuntimeCards.QueueUpdate(card);
                MainMenu.ActiveBook(_menu)?.Synchronize();
                MainMenu.RefreshUpdateEntry(_menu);
                progress.Dismiss();
                CharaDialog.Message(_menu, "CharacterCardResult", Local("已安排角色更新", "Character update queued"),
                    Local($"已保存 {card.DisplayName} {card.Manifest.version}。可在主菜单的「角色卡更新」或卡册里取消。",
                        $"{card.DisplayName} {card.Manifest.version} is queued. Cancel it from Character card updates on the main menu or from the album."));
                return;
            }
            var entry = MainMenu.Collect(_menu, card);
            progress.Dismiss();
            ShowSuccess(entry.Title);
        }
        catch (Exception error)
        {
            if (!IsInsideTree()) return;
            progress?.Dismiss();
            if (RuntimeCards.NeedsRestart) _menu.RefreshButtons();
            ShowFailure(update ? Local("无法安排角色更新", "Couldn't queue the update")
                : Local("无法导入角色卡", "Couldn't import the card"), error);
        }
        finally
        {
            if (IsInstanceValid(progress)) progress!.Dismiss();
            _importing = false;
        }
    }

    private void ShowSuccess(string name)
    {
        var message = GameCompatibility.Workshop
            ? Local($"已收藏 {name} 的预览。游玩时需要启用对应角色模组。",
                $"Saved the preview for {name}. The matching character mod must be enabled to play.")
            : MainMenu.ActiveBook(_menu) == null
            ? Local($"{name} 已加入卡册。选人时打开卡册即可选用。",
                $"{name} was added to the album. Open the album during character selection to use it.")
            : Local($"{name} 已加入卡册。", $"{name} was added to the album.");
        CharaDialog.Message(_menu, "CharacterCardResult", GameCompatibility.Workshop
            ? Local("已收藏预览", "Preview saved") : Local("已导入角色", "Character imported"), message);
    }

    private void ShowFailure(string title, Exception error)
    {
        Log.Warn($"[CharaLib] {error}");
        var message = error switch
        {
            UnauthorizedAccessException => Local("无法读取此文件。请确认文件权限。", "Check that the game can read this file."),
            FileNotFoundException => Local("找不到这张角色卡。请重新选择文件。", "The file could not be found. Select the card again."),
            _ => error.Message
        };
        if (RuntimeCards.NeedsRestart)
            message += Local("\n请重启游戏后再试。", "\nRestart the game before trying again.");
        CharaDialog.Message(_menu, "CharacterCardResult", title, message, new Vector2I(760, 382));
    }

    private CharaDialog Progress(string name, string title, string message, bool canCancel)
    {
        var dialog = new CharaDialog(name, title, canCancel ? Local("取消", "Cancel") : Local("请稍候", "Please wait"));
        dialog.AddMessage(message);
        var indicator = new ProgressBar { Indeterminate = true, ShowPercentage = false,
            CustomMinimumSize = new Vector2(0, 14), MouseFilter = Control.MouseFilterEnum.Ignore };
        indicator.AddThemeStyleboxOverride("background", Plate(Field, Border, ControlRadius));
        indicator.AddThemeStyleboxOverride("fill", Plate(Gold, Gold, ControlRadius));
        dialog.Content.AddChild(indicator);
        if (!canCancel) dialog.SetBusy();
        dialog.ShowWithin(_menu, new Vector2I(700, 330));
        return dialog;
    }
}
