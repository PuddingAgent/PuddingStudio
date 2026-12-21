using PuddingCode.Tasks;

namespace PuddingPlatform.Services.Pipelines;

public sealed class PipelineTaskBlockedException(TaskDependencyEvaluation dependency)
    : InvalidOperationException(dependency.State == TaskDependencyEvaluationState.Waiting
        ? "正在等待前置任务完成，请在看板查看进度，完成后重试。"
        : "前置任务已失败、取消、未完成就归档或已删除，请在看板处理依赖后重试。")
{
    public TaskDependencyEvaluation Dependency { get; } = dependency;
}

internal sealed class PipelineTriggerRejectedException(string message) : InvalidOperationException(message);
