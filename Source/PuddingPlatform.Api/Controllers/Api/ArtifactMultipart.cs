using System.Globalization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.ReleaseCenter;

namespace PuddingPlatform.Controllers.Api;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class ArtifactMultipartAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        context.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }

    internal static async Task<ArtifactFile> UploadAsync(HttpRequest request, ArtifactAccess user,
        ArtifactCatalog catalog, CancellationToken ct)
    {
        if (!user.Upload) throw ArtifactException.Denied();
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 128 } boundary)
            throw ArtifactException.Invalid("请选择要上传的文件。");

        var reader = new MultipartReader(boundary, request.Body);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        PendingFile? pending = null;
        try
        {
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                if (section.AsFileSection() is { } file)
                {
                    if (pending != null || file.Name != "file") throw ArtifactException.Invalid("请一次上传一个文件。");
                    pending = await catalog.StageAsync(user, file.FileName, section.Body, ct);
                }
                else
                {
                    var field = section.AsFormDataSection();
                    if (field == null || fields.Count >= 12 || fields.ContainsKey(field.Name))
                        throw ArtifactException.Invalid("请检查上传信息是否重复。");
                    using var text = new StreamReader(section.Body, leaveOpen: true);
                    var value = new char[1025];
                    var length = await text.ReadBlockAsync(value.AsMemory(), ct);
                    if (length == value.Length) throw ArtifactException.Invalid("上传信息过长。");
                    fields.Add(field.Name, new string(value, 0, length).Trim());
                }
            }
            if (pending == null) throw ArtifactException.Invalid("请选择要上传的文件。");
            string? Field(string key) => fields.GetValueOrDefault(key) is { Length: > 0 } s ? s : null;
            DateTimeOffset? expires = null;
            if (Field("expiresAtUtc") is { } raw)
            {
                if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                    throw ArtifactException.Invalid("请检查到期时间。");
                expires = date;
            }
            return await catalog.CommitAsync(user, pending, new(Field("taskId"), Field("platform"), Field("version"),
                Field("commitSha"), Field("channel"), Field("releaseId"), expires), ct);
        }
        catch (InvalidDataException) { throw ArtifactException.Invalid("上传数据不完整，请重试。"); }
        finally { pending?.Dispose(); }
    }
}
