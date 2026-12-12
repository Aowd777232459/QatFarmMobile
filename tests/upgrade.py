"""Create a database using the actual archived 1.2.1 code and compare it after migration."""
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import zipfile

root = Path(__file__).resolve().parents[1]
project = root / "tests/integration/Integration.csproj"
with tempfile.TemporaryDirectory() as temp:
    folder = Path(temp)
    # Extract a fixed list. No archived build scripts, signing material or app users.
    paths = ["Models/DomainModels.cs", "Models/ViewModels.cs", "Data/MobileDb.cs",
             "Services/PasswordHasher.cs", "Services/AppSession.cs", "Services/QatFarmService.cs"]
    with zipfile.ZipFile(root / "QatFarmMobile_Source_1.2.1_FIXED.zip") as archive:
        for relative in paths:
            (folder / Path(relative).name).write_bytes(archive.read("QatFarmMobile_Android/QatFarm.Mobile/" + relative))
    (folder / "Storage.cs").write_bytes((project.parent / "TestStorage.cs").read_bytes())
    (folder / "Old.csproj").write_text(project.read_text().split("<Compile")[0] + "</ItemGroup></Project>")
    (folder / "Program.cs").write_text("""
using QatFarm.Mobile.Models;
using QatFarm.Mobile.Data;
using QatFarm.Mobile.Services;
using Microsoft.Maui.Storage;
FileSystem.AppDataDirectory=Environment.CurrentDirectory;
var store=new MobileDb();
var db=await store.GetAsync();
var session=new AppSession(store);
var user=(await db.Table<AppUser>().ToListAsync()).Single();
var (hash,salt)=PasswordHasher.HashPassword("fixture-legacy");
user.PasswordHash=hash; user.PasswordSalt=salt; user.Email="old@example.test";
await db.UpdateAsync(user);
if(!(await session.LoginAsync(user.Email,"fixture-legacy")).Success)throw new Exception();
var app=new QatFarmService(store,session);
var farm=new Farm{Name="مزرعة الاختبار القديم"};
var client=new Customer{Name="عميل قديم",OpeningBalance=25};
await app.SaveFarmAsync(farm);
await app.SaveCustomerAsync(client);
var invoice=await app.SaveInvoiceAsync(new(){FarmId=farm.Id,CustomerId=client.Id,
    Items=[new(){QatTypeId=1,Quantity=2,UnitPrice=100.25m},new(){QatTypeId=3,Quantity=1,UnitPrice=300}],
    Expenses=[new(){ExpenseTypeId=1,Amount=20}],AmountPaid=200});
await app.AddCustomerPaymentAsync(client.Id,invoice,50,PaymentMethod.Transfer,"bank");
await app.SaveCultivationExpenseAsync(new(){FarmId=farm.Id,ExpenseTypeId=2,Amount=75});
await db.CloseAsync();
""")
    subprocess.run(["dotnet","run","--project","Old.csproj"],cwd=folder,check=True)
    path = folder / "QatFarmMobile.db3"
    subprocess.run(["dotnet","run","--project",project,"--","upgrade",folder],cwd=root,check=True)
    before, = (folder / "snapshots").glob("upgrade-*.db3")
    count = 0
    with sqlite3.connect(before) as old, sqlite3.connect(path) as new:
        for name, in old.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"):
            columns = ",".join('"' + r[1] + '"' for r in old.execute(f'PRAGMA table_info("{name}")'))
            query = f'SELECT {columns} FROM "{name}"'
            original = old.execute(query).fetchall()
            current = new.execute(query).fetchall()
            assert set(original).issubset(current), f"Previous {name} fields changed"
            if name!="DailyExpenseTypes":
                assert len(current)==len(original), f"Unexpected row count in {name}"
            count += len(original)
    print(f"PASS preserved all fields of {count} rows from archived 1.2.1")
