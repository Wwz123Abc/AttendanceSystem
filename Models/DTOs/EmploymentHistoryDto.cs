namespace AttendanceSystem.Models.DTOs;

/// <summary>
/// 新公司管理员/文员在办理入职时看到的历史任职信息。
/// 只包含曾经在哪些公司/部门任职及起止日期，不包含考勤、工资、手机号等敏感明细。
/// </summary>
public sealed class EmploymentHistoryItemDto
{
    public string CompanyName { get; set; } = "";
    public string DepartmentName { get; set; } = "";
    public string PositionName { get; set; } = "";
    public string EmployeeNo { get; set; } = "";
    public string ContractCompany { get; set; } = "";
    public string? HireDate { get; set; }
    public string? ResignDate { get; set; }
    public string StatusText { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsBlacklisted { get; set; }
}

public sealed class EmploymentHistoryResultDto
{
    public bool HasHistory { get; set; }
    public string Summary { get; set; } = "";
    public List<EmploymentHistoryItemDto> Items { get; set; } = [];
}
