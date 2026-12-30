namespace PuddingRuntime.Services;

internal enum TurnRoundAction
{
    Next,  // 继续本轮下一阶段
    Retry, // 返回循环头，沿用当前轮次计数规则
    Stop,  // 退出循环并结算
    Abort  // 直接结束枚举，仍执行 finally
}
