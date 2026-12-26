# EstirahaLibraryCopier-Windows

برنامج سطح مكتب حقيقي لنظام **Windows 10 / 11** مكتوب بلغة **C#** و**.NET 8** و**WPF** بواجهة عربية كاملة (**RTL**) مستوحاة من مستكشف ملفات Windows.

## المزايا الرئيسية

1. **استراحة الهامور (`http://30.30.30.30:8096`)**: اتصال مباشر عبر واجهة Emby الرسمية (`X-Emby-Authorization` و`/Users/AuthenticateByName` أو مفتاح API)، مع احترام صلاحيات التنزيل (`CanDownload`) الممنوحة للحساب من الخادم.
2. **الاستراحة الثانية (`http://30.10.10.10/`)**: إعدادات مستقلة تماماً دون افتراض استخدام Emby أو اختراع API غير موثق. يتضمن البرنامج:
   - **أداة فحص البوابة (تشخيص آمن)**: تفحص العنوان من جهازك على الشبكة المحلية وتكشف نوع الخادم ونموذج الدخول والروابط وتنتج تقريراً آمناً خالياً من كلمات المرور والكوكيز.
   - **متصفح البوابة المدمج (WebView2)**: يتيح تسجيل الدخول النظامي بحسابك داخل البوابة، استيراد جلسة الدخول للمستكشف، والتقاط أي تنزيل مصرح به تلقائياً إلى مدير التنزيلات الدفعية.
3. **تصفح الأفلام والمسلسلات والمواسم والحلقات**: واجهة مستكشف ملفات مع شريط مسار (Breadcrumbs)، بحث، وتحديد متعدد.
4. **تنزيل دفعي مع الإيقاف والاستكمال**: دعم حقيقي لبروتوكول `HTTP Range (206 Partial Content)` مع التحقق من `ETag`، حفظ مؤقت بصيغة `.part`، عرض السرعة والتقدم والحجم والوقت المتبقي، والتحقق من المساحة الحرة على القرص الداخلي أو الخارجي (USB).
5. **أمان البيانات**: لا توجد أي كلمات مرور أو Tokens ثابتة في المشروع؛ تُشفّر بيانات الجلسة محلياً عبر **Windows DPAPI** لحساب المستخدم الحالي فقط.

## البناء المحلي على Windows 10/11

```powershell
dotnet restore EstirahaLibraryCopier.sln
dotnet build EstirahaLibraryCopier.sln -c Release
dotnet test tests/EstirahaLibraryCopier.Core.Tests/EstirahaLibraryCopier.Core.Tests.csproj -c Release

# إنتاج ملف EXE واحد مستقل (Self-Contained Single-File win-x64)
dotnet publish src/EstirahaLibraryCopier.App/EstirahaLibraryCopier.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -o publish/win-x64
```

سيكون الملف الناتج في:
`publish/win-x64/EstirahaLibraryCopier.exe`

## البناء التلقائي عبر GitHub Actions

تم تضمين ملف Workflow جاهز في:
`.github/workflows/build-windows-exe.yml`

يعمل على بيئة `windows-latest`، ويبني المشروع، ويشغّل الاختبارات، ثم يرفع ملف `EstirahaLibraryCopier.exe` كـ Artifact قابل للتنزيل مباشرة من تبويب **Actions** في GitHub.
