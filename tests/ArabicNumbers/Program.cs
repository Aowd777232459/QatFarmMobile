using QatFarm.Mobile.Services;
static void Equal<T>(T actual,T expected) { if(!Equals(actual,expected)) throw new Exception($"Expected {expected}, got {actual}"); }
Equal(ArabicNumbers.Words(0),"صفر");
Equal(ArabicNumbers.Words(12500),"اثنا عشر ألف وخمسمائة");
Equal(ArabicNumbers.Words(2000),"ألفان");
Equal(ArabicNumbers.Words(3000000),"ثلاثة ملايين");
Equal(ArabicNumbers.Words(-12.50m),"سالب اثنا عشر وخمسون من مائة");
Equal(ArabicNumbers.Words(1.01m),"واحد وواحد من مائة");
Equal(ArabicNumbers.Zakat(100000,20000,5,false),5000m);
Equal(ArabicNumbers.Zakat(100000,20000,5,true),4000m);
Equal(ArabicNumbers.Zakat(100,150,5,true),0m);
Equal(ArabicNumbers.Zakat(100,150,5,false),5m);
Equal(ArabicNumbers.Zakat(100,10,0,true),0m);
Console.WriteLine("Arabic words and both zakat bases passed.");
