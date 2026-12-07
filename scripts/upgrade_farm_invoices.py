"""Farm-specific invoice workspace; run after upgrade_invoice_1_5.py."""
import sys
from pathlib import Path

root=Path(sys.argv[1])
def edit(path, fn):
    f=root/path
    f.write_text(fn(f.read_text(encoding="utf-8-sig")),encoding="utf-8")
def rep(s,a,b):
    if a not in s: raise ValueError("Missing anchor: "+a[:120])
    return s.replace(a,b,1)

def seed(s):
    a=s.index("        if (await db.Table<DailyExpenseType>().CountAsync() == 0)")
    b=s.index("\n    }\n",a)
    return s[:a]+'''        // Add missing categories on both fresh and existing installations.
        var invoiceTypes = await db.Table<DailyExpenseType>().ToListAsync();
        foreach (var name in new[] {"عمال","نقل","سقي","تغليف","عمولة","أخرى",
            "السقي","أجور العمال","السماد","السماد الحديدي","السم الحديدي","المبيدات","الصيانة"})
        {
            if (!invoiceTypes.Any(x => x.Name == name))
                await db.InsertAsync(new DailyExpenseType { Name = name });
        }'''+s[b:]
edit("Data/MobileDb.cs",seed)

def service(s):
    s=rep(s,'if (model.AmountPaid < 0 || model.AmountPaid > model.GrossAmount)',
        '''if (model.Expenses.Any(x => x.ExpenseTypeId <= 0 || x.Amount <= 0 || decimal.Round(x.Amount, 2) != x.Amount))
            throw new InvalidOperationException("حدد نوع كل مصروف وأدخل مبلغًا موجبًا بمنزلتين عشريتين أو احذف السطر غير المستخدم.");
        if (model.AmountPaid < 0 || model.AmountPaid > model.GrossAmount)''')
    s=rep(s,"        SalesInvoice invoice;\n","""        var farm = await db.FindAsync<Farm>(model.FarmId);
        if (farm is null || farm.IsDeleted || (model.Id == 0 && !farm.IsActive))
            throw new InvalidOperationException("اختر مزرعة موجودة ونشطة لإنشاء الفاتورة.");
        var allowedExpenseIds = (await db.Table<DailyExpenseType>().ToListAsync()).Select(x=>x.Id).ToHashSet();
        if (model.Expenses.Any(x=>!allowedExpenseIds.Contains(x.ExpenseTypeId)))
            throw new InvalidOperationException("نوع المصروف غير موجود.");
        SalesInvoice invoice;
""")
    s=rep(s,'        var old = model.Id == 0 ? null : JsonSerializer.Serialize(invoice);',
        '''        if (model.Id != 0 && invoice.FarmId != model.FarmId)
            throw new InvalidOperationException("لا يمكن نقل فاتورة محفوظة إلى مزرعة أخرى.");
        var old = model.Id == 0 ? null : JsonSerializer.Serialize(invoice);''')
    s=rep(s,'foreach (var expense in model.Expenses.Where(x => x.ExpenseTypeId > 0 && x.Amount > 0))',
        'foreach (var expense in model.Expenses)')
    # Retain names of historical expense categories on PDFs.
    s=rep(s,'var expenseTypes = (await GetDailyExpenseTypesAsync()).ToDictionary(x => x.Id, x => x.Name);',
        'var expenseTypes = (await db.Table<DailyExpenseType>().ToListAsync()).ToDictionary(x => x.Id, x => x.Name);')
    return s
edit("Services/QatFarmService.cs",service)

def invoice(s):
    s=rep(s,'<InputSelect class="form-control" @bind-Value="model.FarmId">',
        '<InputSelect class="form-control" @bind-Value="model.FarmId" disabled="@(Id != 0 || ScopedFarm > 0)">')
    s=rep(s,'<div><strong>مصروفات الفاتورة</strong></div>','<div><strong>مصروفات المزرعة داخل الفاتورة</strong><small>تخصم من صافي البيع</small></div>')
    s=rep(s,'            @if (model.Expenses.Count == 0)', '''            <div class="farm-expense-hint">
                <strong>@(farms.FirstOrDefault(f=>f.Id==model.FarmId)?.Name ?? "اختر المزرعة أولًا")</strong>
                <small>سجّل هنا مصروفات هذه الفاتورة المدفوعة فقط، ولا تكرر مصروفات التربية المسجلة مسبقًا.</small>
            </div>
            <div class="farm-expense-quick">
                @foreach(var type in expenseTypes.Where(t=>QuickNames.Contains(t.Name)))
                {
                    <button type="button" class="btn compact" @onclick="() => AddExpense(type.Id)">＋ @type.Name</button>
                }
            </div>
            @if (model.Expenses.Count == 0)''')
    a=s.index('                <div class="accounting-table-wrap">',s.index('class="farm-expense-quick"'))
    b=s.index('\n            }\n        </section>',a)
    s=s[:a]+'''                <div class="farm-expense-grid">
                    @for (var i=0;i<model.Expenses.Count;i++)
                    {
                        var index=i;
                        var expense=model.Expenses[index];
                        <div class="farm-expense-row" @key="expense">
                            <div class="farm-expense-row-head"><strong>مصروف @ArabicNumbers.Count(index+1)</strong><button type="button" class="btn small danger" @onclick="() => RemoveExpense(index)">حذف</button></div>
                            <label>نوع المصروف
                                <InputSelect class="form-control" @bind-Value="expense.ExpenseTypeId">
                                    <option value="0">اختر النوع</option>
                                    @foreach(var t in expenseTypes){<option value="@t.Id">@t.Name</option>}
                                </InputSelect>
                            </label>
                            <label>المبلغ (ريال يمني)<input class="form-control" type="number" min="0.01" step="0.01" @bind="expense.Amount" @bind:event="oninput" /></label>
                            <small class="number-spelling">@ArabicNumbers.Money(expense.Amount)</small>
                            <label>البيان <InputText class="form-control" @bind-Value="expense.Notes" placeholder="تفاصيل المصروف" /></label>
                        </div>
                    }
                </div>'''+s[b:]
    s=rep(s,'            }\n        </section>\n\n        <div class="invoice-bottom-grid">','''            }
            <div class="farm-expense-total"><span>إجمالي مصروفات الفاتورة</span><strong>@ArabicNumbers.Money(model.TotalExpenses)</strong></div>
        </section>

        <div class="invoice-bottom-grid">''')
    s=rep(s,'[Parameter] public long Id { get; set; }','''[Parameter] public long Id { get; set; }
    [SupplyParameterFromQuery(Name="farm")] public long? FarmQuery { get; set; }
    private long ScopedFarm => FarmQuery.GetValueOrDefault()>0 && farms.Any(f=>f.Id==FarmQuery && f.IsActive)?FarmQuery.GetValueOrDefault():0;
    private static readonly HashSet<string> QuickNames = ["السقي","أجور العمال","السماد","السماد الحديدي","السم الحديدي","المبيدات","الصيانة","نقل"];''')
    s=rep(s,'farms = await Service.GetFarmsAsync(true);','farms = await Service.GetFarmsAsync();')
    s=rep(s,'model = Id == 0 ? new InvoiceEditorModel() : await Service.GetInvoiceEditorAsync(Id);',
        'model = Id == 0 ? new InvoiceEditorModel { FarmId=ScopedFarm } : await Service.GetInvoiceEditorAsync(Id);')
    s=rep(s,'private void AddExpense() => model.Expenses.Add(new());','private void AddExpense() => model.Expenses.Add(new());\n    private void AddExpense(long typeId) => model.Expenses.Add(new() { ExpenseTypeId=typeId });')
    # Explicit zero-argument lambda avoids ambiguity between quick-add overloads.
    s=rep(s,'@onclick="AddExpense"','@onclick="() => AddExpense()"')
    s=s.replace('Nav.NavigateTo("/invoices")','Nav.NavigateTo($"/invoices?farm={model.FarmId}&year={model.InvoiceDate.Year}")')
    return s
edit("Components/Pages/InvoiceEdit.razor",invoice)

def farms(s):
    s=rep(s,'@inject AppSession Session','@inject AppSession Session\n@inject NavigationManager Nav')
    s=rep(s,'  @if (Session.IsAdmin)\n  {','''  <div class="actions">
    <button class="btn small" @onclick='() => Nav.NavigateTo($"/invoices?farm={farm.Id}")'>فواتير المزرعة</button>
    @if(farm.IsActive){<button class="btn small primary" @onclick='() => Nav.NavigateTo($"/invoice/new?farm={farm.Id}")'>فاتورة جديدة</button>}
    <button class="btn small" @onclick='() => Nav.NavigateTo($"/reports?farm={farm.Id}")'>تقارير المزرعة</button>
  </div>
  @if (Session.IsAdmin)
  {''')
    return s
edit("Components/Pages/Farms.razor",farms)

def reports(s):
    s=rep(s,'@bind-Value="farmId"','@bind-Value="farmId" @bind-Value:after="ClearSummary"')
    s=rep(s,'@bind="year"','@bind="year" @bind:after="ClearSummary"')
    s=rep(s,'private List<Farm> farms=[];','[SupplyParameterFromQuery(Name="farm")] public long? FarmQuery { get; set; }\n private List<Farm> farms=[];')
    s=rep(s,'protected override async Task OnInitializedAsync()=>farms=await Service.GetFarmsAsync(true);',
        '''protected override async Task OnParametersSetAsync()
 {
  farms=await Service.GetFarmsAsync();
  if(FarmQuery is long id && farms.Any(f=>f.Id==id)){farmId=id;await ShowAsync();}
 }
 private void ClearSummary(){summary=null;invoices=[];message=null;}''')
    s=rep(s,'<div class="stat-card"><span>خسائر التربية</span>', '''<div class="stat-card"><span>مصروفات فواتير البيع</span><strong>@ArabicNumbers.Money(summary.InvoiceExpenses)</strong></div>
  <div class="stat-card"><span>الزكاة</span><strong>@ArabicNumbers.Money(summary.Zakat)</strong></div>
  <div class="stat-card"><span>خسائر التربية</span>''')
    return s
edit("Components/Pages/Reports.razor",reports)

css=root/"wwwroot/css/app.css"
with css.open("a",encoding="utf-8") as f:
    f.write("""
.farm-expense-hint,.farm-expense-total{display:grid;gap:6px;background:#eaf5ef;color:#184638;padding:12px;border-radius:12px;margin:12px 0;overflow-wrap:anywhere}
.farm-expense-quick{display:flex;flex-wrap:wrap;gap:8px;margin:12px 0}
.farm-expense-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,250px),1fr));gap:12px}
.farm-expense-row{display:grid;gap:8px;padding:14px;border:1px solid #9ebcac88;border-radius:14px;min-width:0}
.farm-expense-row label{display:grid;gap:4px}.farm-expense-row input,.farm-expense-row select{width:100%;min-width:0;box-sizing:border-box}
.farm-expense-row-head{display:flex;justify-content:space-between;align-items:center;gap:8px}
.farm-expense-total strong{font-size:1.15rem}
.farm-register{display:grid;gap:14px}.farm-register .farm-register-title{padding:18px;background:#174d3e;color:white;border-radius:16px}
.farm-register-title h1,.farm-register-title p{color:white;margin:5px 0}
.farm-picker{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,140px),1fr));gap:8px}
.farm-picker button{white-space:normal;text-align:right;min-height:48px}
.farm-register .invoice-register-values{grid-template-columns:repeat(auto-fit,minmax(min(100%,130px),1fr))}
.farm-register .invoice-register-values strong{font-size:.9rem}
.farm-register-summary{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,145px),1fr));gap:10px}
.farm-register-summary>div{border:1px solid #9ebcac88;border-radius:12px;padding:12px;display:grid;gap:5px;overflow-wrap:anywhere}
""")
print("Farm-specific invoice expense workspace applied.")
