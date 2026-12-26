using System.Text;
using PuddingCode.Platform;

namespace PuddingPlatform.Services;

internal static class AgentQuestionForm
{
    private static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max;
    private static bool Id(string? value) => Valid(value, 128) && value == value!.Trim();

    public static QuestionItem[] Validate(AskUserQuestionArgs form)
    {
        if (!Valid(form.Title, 256) || !Valid(form.Description, 8000))
            throw new ArgumentException("请填写标题（最多 256 字）和说明（最多 8000 字）。");
        if (form.Images is { Length: > 12 }) throw new ArgumentException("最多附 12 张图片。");
        foreach (var image in form.Images ?? [])
        {
            if (image is null || !Valid(image.Url, 2048) || image.Caption?.Length > 512 ||
                image.Url.Any(char.IsControl) || image.Url.Contains('\\') ||
                !(image.Url.StartsWith('/') && !image.Url.StartsWith("//") ||
                  Uri.TryCreate(image.Url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                  uri.Host.Length > 0 && uri.UserInfo.Length == 0))
                throw new ArgumentException("图片请使用站内路径或 HTTPS 地址，并检查图片说明。");
        }

        if (form.Questions is not { Length: >= 1 and <= 32 })
            throw new ArgumentException("请提供 1 至 32 道题目。");
        var ids = new HashSet<string>();
        return form.Questions.Select(q =>
        {
            if (q is null || !Id(q.Id) || !ids.Add(q.Id) || !Valid(q.Prompt, 2000) || q.Placeholder?.Length > 512)
                throw new ArgumentException("请检查题目编号是否唯一，并填写问题内容。");
            if (q.Kind == "free_text" && q.Options is not { Length: > 0 })
                return q with { AllowOther = false };
            if (q.Kind is not ("single_select" or "multi_select") || q.Options is not { Length: >= 1 and <= 64 })
                throw new ArgumentException("请使用单选、多选或简答题。选择题需提供 1 至 64 个选项，简答题无需选项。");
            var options = new HashSet<string>();
            if (q.Options.Any(o => o is null || !Id(o.Id) || !options.Add(o.Id) || !Valid(o.Label, 512)))
                throw new ArgumentException("请为每个选项填写不重复的编号和选项内容。");
            return q with { AllowOther = true };
        }).ToArray();
    }

    public static string Format(AgentQuestionDto card, QuestionAnswerRequest request)
    {
        var message = new StringBuilder().Append("## 用户回复 · ").AppendLine(card.Title);
        var answers = request.Answers ?? [];
        if (!string.IsNullOrWhiteSpace(request.OverrideFeedback))
        {
            if (answers.Length > 0 || request.OverrideFeedback.Length > 16000)
                throw new ArgumentException("整单意见请单独提交，最多 16000 字。");
            return message.AppendLine().Append("**整单意见** ").Append(request.OverrideFeedback.Trim()).ToString();
        }

        var byId = new Dictionary<string, QuestionAnswerItem>();
        foreach (var a in answers)
            if (a is null || !Id(a.QuestionId) || !byId.TryAdd(a.QuestionId, a) ||
                !card.Questions.Any(q => q.Id == a.QuestionId))
                throw new ArgumentException("题目编号重复或不存在，请刷新问题单后重试。");

        foreach (var q in card.Questions)
        {
            var a = byId.GetValueOrDefault(q.Id);
            var selected = a?.SelectedOptionIds ?? [];
            var other = a?.OtherText?.Trim();
            var free = a?.FreeText?.Trim();
            var parts = new List<string>();
            if (q.Kind == "free_text")
            {
                if (selected.Length > 0 || !string.IsNullOrEmpty(other))
                    throw new ArgumentException("简答题请直接填写文字。");
                if (!string.IsNullOrEmpty(free)) parts.Add(free);
            }
            else
            {
                if (!string.IsNullOrEmpty(free) || q.Kind == "single_select" && selected.Length > 1 ||
                    selected.Length > q.Options!.Length || selected.Distinct().Count() != selected.Length)
                    throw new ArgumentException("请检查单选题和多选题的选择。");
                foreach (var id in selected)
                    parts.Add(q.Options!.FirstOrDefault(o => o.Id == id)?.Label ??
                        throw new ArgumentException("选项不存在，请刷新问题单后重试。"));
                if (!string.IsNullOrEmpty(other)) parts.Add("其他意见：" + other);
            }
            if (parts.Count == 0 && q.Required) throw new ArgumentException($"请回答「{q.Prompt}」或填写整单意见。");
            message.AppendLine().Append("**").Append(q.Prompt).AppendLine("**  ")
                .AppendLine(parts.Count == 0 ? "未填写" : string.Join("、", parts));
            if (message.Length > 32000) throw new ArgumentException("回复过长，请精简后重试。");
        }
        return message.ToString();
    }
}
