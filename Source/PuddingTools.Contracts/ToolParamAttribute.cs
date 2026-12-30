namespace PuddingCode.Tools;

/// <summary>声明 Tool 参数字段描述。</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class ToolParamAttribute(string description) : Attribute
{
    public string Description { get; } = description;
}
