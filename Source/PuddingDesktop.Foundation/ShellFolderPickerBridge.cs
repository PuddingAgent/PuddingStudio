namespace PuddingDesktop.Foundation;

/// <summary>每个主工作台一份。消息、导航与对话框续体都在 UI 线程执行。</summary>
public sealed class ShellFolderPickerBridge(Func<Task<string?>> pickFolder, Action<Exception> reportError)
{
    private bool _busy;
    private long _document;

    // 重载同一个 URL 也会换文档，不能只比较 origin。
    public void OnDocumentChanged() => _document++;

    public async Task HandleAsync(string source, Uri? origin, string json, Func<string, bool> tryPost)
    {
        if (!ShellFolderPickerProtocol.IsTrustedSource(source, origin)
            || !ShellFolderPickerProtocol.TryParseRequest(json, out var request)) return;

        var document = _document;
        var id = request.RequestId;
        if (!tryPost(ShellFolderPickerProtocol.BuildAck(id))) return;
        if (_busy)
        {
            tryPost(ShellFolderPickerProtocol.BuildError(id, "已有一个文件夹选择对话框在打开"));
            return;
        }

        _busy = true;
        string response;
        try
        {
            var selected = await pickFolder();
            if (document != _document) return;
            response = selected is null
                ? ShellFolderPickerProtocol.BuildCancelled(id)
                : ShellFolderPickerProtocol.ValidatePickedPath(selected) is { } path
                    ? ShellFolderPickerProtocol.BuildPicked(id, path)
                    : ShellFolderPickerProtocol.BuildError(id, "请选择可访问的本地目录");
        }
        catch (Exception ex)
        {
            reportError(ex);
            response = ShellFolderPickerProtocol.BuildError(id, "无法打开文件夹选择器");
        }
        finally { _busy = false; }

        if (document == _document) tryPost(response);
    }
}
