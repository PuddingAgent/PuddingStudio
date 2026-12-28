namespace PuddingCode.Security;

public static class SkillPackageNames
{
    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 128 } &&
        System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[a-z0-9\-]+\z") &&
        !System.Text.RegularExpressions.Regex.IsMatch(id, @"\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])\z");

    // 版本是对象键的一个路径段，长度与 SkillPackageEntity.Version 一致。
    public static bool IsValidVersion(string? version) =>
        version is { Length: > 0 and <= 64 } &&
        System.Text.RegularExpressions.Regex.IsMatch(version, @"\A[A-Za-z0-9][A-Za-z0-9_+-]*(?:\.[A-Za-z0-9_+-]+)*\z");
}
