using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.Billing
{
    public class SaveExpenseCategoryRequest
    {
        [Required, MaxLength(100)]
        public string Name { get; set; } = string.Empty;
    }

    public class ExpenseCategoryDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = null!;
    }

    public class SaveExpenseRequest
    {
        [Required]
        public Guid CategoryId { get; set; }

        [Required]
        public DateOnly SpentOn { get; set; }

        [Range(0.01, 9_999_999)]
        public decimal Amount { get; set; }

        [MaxLength(200)]
        public string? Payee { get; set; }

        [MaxLength(50)]
        public string? PaymentMode { get; set; }

        [MaxLength(1000)]
        public string? Note { get; set; }
    }

    public class ExpenseDto
    {
        public Guid Id { get; set; }
        public Guid CategoryId { get; set; }
        public string CategoryName { get; set; } = null!;
        public DateOnly SpentOn { get; set; }
        public decimal Amount { get; set; }
        public string? Payee { get; set; }
        public string? PaymentMode { get; set; }
        public string? Note { get; set; }
    }

    public class ExpenseCategoryTotalDto
    {
        public string CategoryName { get; set; } = null!;
        public decimal Total { get; set; }
    }

    public class ExpenseListDto
    {
        public List<ExpenseDto> Items { get; set; } = [];
        public decimal Total { get; set; }
        public List<ExpenseCategoryTotalDto> ByCategory { get; set; } = [];
    }
}
