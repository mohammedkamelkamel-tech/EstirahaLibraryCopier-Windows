import { useMemo, useState } from 'react';
import {
  Check,
  Copy,
  Download,
  FileCode2,
  Folder,
  FolderOpen,
  Search,
  ShieldCheck,
  Terminal,
  Globe,
} from 'lucide-react';
import projectData from './data/projectFiles.json';

interface ProjectFileEntry {
  path: string;
  relativePath: string;
  name: string;
  sizeBytes: number;
  lines: number;
  content: string;
}

type ActiveSection = 'files' | 'build' | 'portal2';

const FILES: ProjectFileEntry[] = projectData.files;
const VERSION: string = projectData.version;
const ZIP_SIZE_BYTES: number = projectData.zipSizeBytes;
const EXE_SIZE_BYTES: number = projectData.exeSizeBytes;
const EXE_FILE_NAME: string = projectData.exeFileName;
const EXE_SHA256: string = projectData.exeSha256;
const TESTS_PASSED: number = projectData.testsPassed;
const TESTS_TOTAL: number = projectData.testsTotal;

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} بايت`;
  const kb = bytes / 1024;
  if (kb < 1024) return `${kb.toFixed(1)} ك.ب`;
  return `${(kb / 1024).toFixed(2)} م.ب`;
}

function getGroupLabel(relPath: string): string {
  if (relPath.startsWith('.github/')) return 'GitHub Actions';
  if (relPath.startsWith('src/EstirahaLibraryCopier.Core/')) return 'Core (.NET 8)';
  if (relPath.startsWith('src/EstirahaLibraryCopier.App/')) return 'WPF App (RTL)';
  if (relPath.startsWith('tests/')) return 'الاختبارات (xUnit)';
  return 'ملفات الحل الرئيسية';
}

const GROUP_ORDER = [
  'ملفات الحل الرئيسية',
  'GitHub Actions',
  'Core (.NET 8)',
  'WPF App (RTL)',
  'الاختبارات (xUnit)',
];

export default function App() {
  const [section, setSection] = useState<ActiveSection>('files');
  const [searchQuery, setSearchQuery] = useState('');
  const [selectedPath, setSelectedPath] = useState<string>(
    FILES.find((f) => f.relativePath === 'src/EstirahaLibraryCopier.App/Views/MainWindow.xaml')
      ?.path ?? FILES[0]?.path ?? '',
  );
  const [copiedPath, setCopiedPath] = useState<string | null>(null);
  const [copiedSnippet, setCopiedSnippet] = useState<string | null>(null);

  const filteredFiles = useMemo(() => {
    const q = searchQuery.trim().toLowerCase();
    if (!q) return FILES;
    return FILES.filter(
      (f) =>
        f.relativePath.toLowerCase().includes(q) ||
        f.name.toLowerCase().includes(q) ||
        f.content.toLowerCase().includes(q),
    );
  }, [searchQuery]);

  const groupedFiles = useMemo(() => {
    const map = new Map<string, ProjectFileEntry[]>();
    for (const label of GROUP_ORDER) {
      map.set(label, []);
    }
    for (const file of filteredFiles) {
      const label = getGroupLabel(file.relativePath);
      const list = map.get(label) ?? [];
      list.push(file);
      map.set(label, list);
    }
    return Array.from(map.entries()).filter(([, items]) => items.length > 0);
  }, [filteredFiles]);

  const activeFile = useMemo(
    () => FILES.find((f) => f.path === selectedPath) ?? filteredFiles[0] ?? FILES[0],
    [selectedPath, filteredFiles],
  );

  const totalLines = useMemo(() => FILES.reduce((sum, f) => sum + f.lines, 0), []);

  const handleCopyFile = async (file: ProjectFileEntry) => {
    try {
      await navigator.clipboard.writeText(file.content);
      setCopiedPath(file.path);
      window.setTimeout(() => setCopiedPath(null), 1800);
    } catch {
      // Clipboard fallback ignored
    }
  };

  const handleCopyCommand = async (id: string, text: string) => {
    try {
      await navigator.clipboard.writeText(text);
      setCopiedSnippet(id);
      window.setTimeout(() => setCopiedSnippet(null), 1800);
    } catch {
      // Clipboard fallback ignored
    }
  };

  return (
    <div dir="rtl" className="min-h-screen flex flex-col bg-slate-50 text-slate-900">
      {/* Top Bar Contract: 3 clean zones separated by gap-8 */}
      <header className="sticky top-0 z-20 bg-white border-b border-slate-200 px-6 py-3.5">
        <div className="max-w-[1440px] mx-auto flex items-center justify-between gap-8">
          <button
            type="button"
            onClick={() => setSection('files')}
            className="text-lg font-bold tracking-tight text-slate-900 whitespace-nowrap shrink-0 cursor-pointer"
          >
            EstirahaLibraryCopier-Windows
          </button>

          <nav className="flex items-center gap-6 text-sm font-medium text-slate-600">
            <button
              type="button"
              onClick={() => setSection('files')}
              className={`whitespace-nowrap shrink-0 pb-0.5 transition-colors cursor-pointer ${
                section === 'files'
                  ? 'text-[#0F6CBD] border-b-2 border-[#0F6CBD] font-semibold'
                  : 'hover:text-slate-900'
              }`}
            >
              ملفات المشروع
            </button>
            <button
              type="button"
              onClick={() => setSection('build')}
              className={`whitespace-nowrap shrink-0 pb-0.5 transition-colors cursor-pointer ${
                section === 'build'
                  ? 'text-[#0F6CBD] border-b-2 border-[#0F6CBD] font-semibold'
                  : 'hover:text-slate-900'
              }`}
            >
              البناء وGitHub Actions
            </button>
            <button
              type="button"
              onClick={() => setSection('portal2')}
              className={`whitespace-nowrap shrink-0 pb-0.5 transition-colors cursor-pointer ${
                section === 'portal2'
                  ? 'text-[#0F6CBD] border-b-2 border-[#0F6CBD] font-semibold'
                  : 'hover:text-slate-900'
              }`}
            >
              فحص الاستراحة الثانية
            </button>
          </nav>

          <a
            href={`/${EXE_FILE_NAME}`}
            download={EXE_FILE_NAME}
            className="inline-flex items-center gap-2 px-4 py-2 text-xs font-semibold text-white bg-[#0F6CBD] hover:bg-[#0C5AA0] rounded-md transition-colors whitespace-nowrap shrink-0"
          >
            <Download className="w-4 h-4" />
            <span>تحميل EXE (الإصدار {VERSION})</span>
          </a>
        </div>
      </header>

      {/* Summary Strip */}
      <div className="bg-white border-b border-slate-200 px-6 py-3">
        <div className="max-w-[1440px] mx-auto flex flex-wrap items-center justify-between gap-4 text-xs text-slate-600">
          <div className="flex flex-wrap items-center gap-2.5">
            <span className="font-semibold text-slate-900">الإصدار {VERSION} · C# · .NET 8 · WPF (RTL)</span>
            <span aria-hidden="true">/</span>
            <span>win-x64 Self-Contained Single-File EXE ({formatBytes(EXE_SIZE_BYTES)})</span>
            <span aria-hidden="true">/</span>
            <span className="text-emerald-700 font-medium tabular-nums">
              البناء ناجح (0 أخطاء) · الاختبارات {TESTS_PASSED}/{TESTS_TOTAL} ناجحة
            </span>
          </div>
          <div className="flex items-center gap-3 tabular-nums">
            <span>{FILES.length} ملفاً فعلياً</span>
            <span aria-hidden="true">·</span>
            <span>{totalLines.toLocaleString('en-US')} سطر برمجي</span>
            <span aria-hidden="true">·</span>
            <a
              href="/EstirahaLibraryCopier-Windows.zip"
              download="EstirahaLibraryCopier-Windows.zip"
              className="text-[#0F6CBD] font-medium hover:underline"
            >
              تحميل الكود المصدري ZIP ({formatBytes(ZIP_SIZE_BYTES)})
            </a>
          </div>
        </div>
      </div>

      {/* Main Content */}
      <main className="flex-1 max-w-[1440px] w-full mx-auto px-6 py-6">
        {section === 'files' && (
          <div className="grid grid-cols-1 lg:grid-cols-12 gap-5 items-stretch min-h-[calc(100vh-195px)]">
            {/* Sidebar File Tree */}
            <aside className="lg:col-span-4 xl:col-span-3 bg-white border border-slate-200 rounded-lg flex flex-col overflow-hidden">
              <div className="p-3 border-b border-slate-200">
                <div className="relative">
                  <Search className="w-4 h-4 text-slate-400 absolute right-3 top-1/2 -translate-y-1/2 pointer-events-none" />
                  <input
                    type="text"
                    value={searchQuery}
                    onChange={(e) => setSearchQuery(e.target.value)}
                    placeholder="ابحث داخل ملفات المشروع..."
                    className="w-full pr-9 pl-3 py-2 text-xs bg-slate-50 border border-slate-200 rounded-md focus:outline-none focus:border-[#0F6CBD] focus:bg-white"
                  />
                </div>
              </div>

              <div className="flex-1 overflow-y-auto p-2 space-y-4 max-h-[680px]">
                {groupedFiles.length === 0 ? (
                  <p className="text-xs text-slate-500 text-center py-8">
                    لا توجد ملفات مطابقة لنتيجة البحث.
                  </p>
                ) : (
                  groupedFiles.map(([group, items]) => (
                    <div key={group}>
                      <div className="flex items-center justify-between px-2 py-1 text-xs font-semibold text-slate-500">
                        <span className="inline-flex items-center gap-1.5">
                          <FolderOpen className="w-3.5 h-3.5 text-[#0F6CBD]" />
                          {group}
                        </span>
                        <span className="tabular-nums">{items.length}</span>
                      </div>
                      <ul className="mt-1 space-y-0.5">
                        {items.map((file) => {
                          const isSelected = activeFile?.path === file.path;
                          return (
                            <li key={file.path}>
                              <button
                                type="button"
                                onClick={() => setSelectedPath(file.path)}
                                className={`w-full text-right px-2.5 py-1.5 rounded-md text-xs flex items-center justify-between gap-2 transition-colors cursor-pointer ${
                                  isSelected
                                    ? 'bg-[#EAF3FB] text-[#0F6CBD] font-semibold'
                                    : 'text-slate-700 hover:bg-slate-100'
                                }`}
                              >
                                <span className="inline-flex items-center gap-2 min-w-0">
                                  <FileCode2 className="w-3.5 h-3.5 shrink-0 opacity-75" />
                                  <span className="truncate font-mono text-[11.5px]" dir="ltr">
                                    {file.name}
                                  </span>
                                </span>
                                <span className="text-[11px] text-slate-400 tabular-nums shrink-0">
                                  {file.lines}
                                </span>
                              </button>
                            </li>
                          );
                        })}
                      </ul>
                    </div>
                  ))
                )}
              </div>
            </aside>

            {/* Code Viewer */}
            <section className="lg:col-span-8 xl:col-span-9 bg-white border border-slate-200 rounded-lg flex flex-col overflow-hidden">
              {activeFile && (
                <>
                  <div className="px-4 py-3 border-b border-slate-200 flex flex-wrap items-center justify-between gap-3 bg-slate-50/70">
                    <div className="min-w-0">
                      <div
                        className="font-mono text-xs font-medium text-slate-900 truncate"
                        dir="ltr"
                      >
                        {activeFile.path}
                      </div>
                      <div className="text-[11.5px] text-slate-500 mt-0.5 tabular-nums">
                        {activeFile.lines} سطر · {formatBytes(activeFile.sizeBytes)}
                      </div>
                    </div>

                    <button
                      type="button"
                      onClick={() => handleCopyFile(activeFile)}
                      className="inline-flex items-center gap-1.5 px-3 py-1.5 text-xs font-medium bg-white border border-slate-200 rounded-md hover:bg-slate-100 text-slate-700 transition-colors cursor-pointer whitespace-nowrap shrink-0"
                    >
                      {copiedPath === activeFile.path ? (
                        <>
                          <Check className="w-3.5 h-3.5 text-emerald-600" />
                          <span>تم النسخ</span>
                        </>
                      ) : (
                        <>
                          <Copy className="w-3.5 h-3.5" />
                          <span>نسخ محتوى الملف</span>
                        </>
                      )}
                    </button>
                  </div>

                  <div className="flex-1 overflow-auto bg-[#0F172A] text-slate-100 p-4 max-h-[680px]">
                    <pre
                      dir="ltr"
                      className="text-xs leading-relaxed font-mono whitespace-pre overflow-x-auto"
                    >
                      <code>{activeFile.content}</code>
                    </pre>
                  </div>
                </>
              )}
            </section>
          </div>
        )}

        {section === 'build' && (
          <div className="grid grid-cols-1 lg:grid-cols-12 gap-6">
            <div className="lg:col-span-7 bg-white border border-slate-200 rounded-lg p-6 space-y-6">
              <div>
                <h1 className="text-xl font-bold text-slate-900">
                  إصدار EXE الجديد ({VERSION}) والبناء عبر GitHub Actions
                </h1>
                <p className="text-sm text-slate-600 mt-2 leading-relaxed">
                  تم بناء الإصدار <strong>{VERSION}</strong> فعلياً باستخدام .NET 8 SDK 8.0.428 مع ترجمة
                  جميع ملفات XAML/BAML، ونجاح جميع اختبارات xUnit ({TESTS_PASSED}/{TESTS_TOTAL}) بما فيها
                  اختبارات تنزيل فعلية عبر خوادم HTTP محلية مع التحقق ببصمة SHA-256 لجسر التصفح والتحديد داخل{' '}
                  <strong>WebView2</strong> وطريقتي <strong>«نسخ المسلسل وحلقاته»</strong> و
                  <strong>«نسخ المجلد بالكامل»</strong> على الاستراحتين مع استكمال HTTP Range (206)، وإنتاج ملف{' '}
                  {EXE_FILE_NAME} جاهز للتنزيل مباشرة.
                </p>
                <div className="mt-4 flex flex-wrap items-center gap-3">
                  <a
                    href={`/${EXE_FILE_NAME}`}
                    download={EXE_FILE_NAME}
                    className="inline-flex items-center gap-2 px-4 py-2 text-xs font-semibold text-white bg-[#0F6CBD] hover:bg-[#0C5AA0] rounded-md transition-colors"
                  >
                    <Download className="w-4 h-4" />
                    <span>تحميل {EXE_FILE_NAME} ({formatBytes(EXE_SIZE_BYTES)})</span>
                  </a>
                  <a
                    href="/EstirahaLibraryCopier-Windows.zip"
                    download="EstirahaLibraryCopier-Windows.zip"
                    className="inline-flex items-center gap-2 px-4 py-2 text-xs font-semibold border border-slate-200 rounded-md hover:bg-slate-50 text-slate-800 transition-colors"
                  >
                    <Download className="w-4 h-4" />
                    <span>تحميل الكود المصدري ZIP ({formatBytes(ZIP_SIZE_BYTES)})</span>
                  </a>
                </div>
                <p className="mt-2 text-[11.5px] font-mono text-slate-500 break-all" dir="ltr">
                  SHA-256: {EXE_SHA256}
                </p>
              </div>

              <div className="border-t border-slate-200 pt-5 space-y-3">
                <div className="flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-900 inline-flex items-center gap-2">
                    <Terminal className="w-4 h-4 text-[#0F6CBD]" />
                    <span>أمر النشر المحلي على Windows 10/11</span>
                  </h2>
                  <button
                    type="button"
                    onClick={() =>
                      handleCopyCommand(
                        'publish',
                        'dotnet publish src/EstirahaLibraryCopier.App/EstirahaLibraryCopier.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/win-x64',
                      )
                    }
                    className="inline-flex items-center gap-1.5 text-xs text-[#0F6CBD] hover:underline cursor-pointer"
                  >
                    {copiedSnippet === 'publish' ? 'تم النسخ' : 'نسخ الأمر'}
                  </button>
                </div>
                <pre
                  dir="ltr"
                  className="bg-slate-900 text-slate-100 rounded-md p-4 text-xs font-mono overflow-x-auto leading-relaxed"
                >
{`dotnet restore EstirahaLibraryCopier.sln
dotnet build EstirahaLibraryCopier.sln -c Release
dotnet test tests/EstirahaLibraryCopier.Core.Tests/EstirahaLibraryCopier.Core.Tests.csproj -c Release

dotnet publish src/EstirahaLibraryCopier.App/EstirahaLibraryCopier.App.csproj \\
  -c Release -r win-x64 --self-contained true \\
  -p:PublishSingleFile=true \\
  -p:IncludeNativeLibrariesForSelfExtract=true \\
  -p:EnableCompressionInSingleFile=true \\
  -o publish/win-x64`}
                </pre>
              </div>

              <div className="border-t border-slate-200 pt-5 space-y-2">
                <h2 className="text-sm font-semibold text-slate-900">
                  خطوات الحصول على EXE من GitHub Actions
                </h2>
                <ol className="list-decimal list-inside space-y-2 text-sm text-slate-700 leading-relaxed">
                  <li>
                    حمّل ملف <span className="font-mono text-xs">EstirahaLibraryCopier-Windows.zip</span> أو ادفع المستودع مباشرة إلى GitHub.
                  </li>
                  <li>
                    افتح تبويب <strong>Actions</strong> ثم اختر سير العمل{' '}
                    <span className="font-mono text-xs">Build EstirahaLibraryCopier-Windows EXE</span>.
                  </li>
                  <li>
                    يعمل سير العمل على <span className="font-mono text-xs">windows-latest</span> ويبني المشروع ويشغّل الاختبارات ثم يرفع الملف الجاهز{' '}
                    <span className="font-mono text-xs">EstirahaLibraryCopier-win-x64-EXE</span> للتنزيل المباشر.
                  </li>
                </ol>
              </div>
            </div>

            <div className="lg:col-span-5 bg-white border border-slate-200 rounded-lg p-6 space-y-5">
              <h2 className="text-base font-bold text-slate-900 inline-flex items-center gap-2">
                <ShieldCheck className="w-4 h-4 text-emerald-700" />
                <span>ملخص التحقق والأمان</span>
              </h2>

              <dl className="divide-y divide-slate-200 text-sm">
                <div className="py-3 flex items-center justify-between gap-4">
                  <dt className="text-slate-500">حالة البناء (.NET 8 + WPF)</dt>
                  <dd className="font-semibold text-emerald-700">ناجح · 0 أخطاء · 0 تحذيرات</dd>
                </div>
                <div className="py-3 flex items-center justify-between gap-4">
                  <dt className="text-slate-500">اختبارات xUnit</dt>
                  <dd className="font-semibold text-emerald-700 tabular-nums">
                    {TESTS_PASSED} / {TESTS_TOTAL} ناجحة
                  </dd>
                </div>
                <div className="py-3 flex items-center justify-between gap-4">
                  <dt className="text-slate-500">هدف النشر</dt>
                  <dd className="font-mono text-xs text-slate-900">win-x64 · Single-File EXE</dd>
                </div>
                <div className="py-3 flex items-center justify-between gap-4">
                  <dt className="text-slate-500">تخزين بيانات الدخول</dt>
                  <dd className="text-slate-900">مشفّر محلياً عبر Windows DPAPI</dd>
                </div>
                <div className="py-3 flex items-center justify-between gap-4">
                  <dt className="text-slate-500">كلمات مرور أو Tokens ثابتة</dt>
                  <dd className="font-semibold text-emerald-700">لا يوجد نهائياً</dd>
                </div>
                <div className="py-3 flex items-center justify-between gap-4">
                  <dt className="text-slate-500">صلاحيات Emby</dt>
                  <dd className="text-slate-900">التزام كامل بـ CanDownload</dd>
                </div>
              </dl>

              <div className="pt-2">
                <button
                  type="button"
                  onClick={() => {
                    const wf = FILES.find(
                      (f) => f.relativePath === '.github/workflows/build-windows-exe.yml',
                    );
                    if (wf) setSelectedPath(wf.path);
                    setSection('files');
                  }}
                  className="w-full py-2.5 px-4 text-xs font-semibold border border-slate-200 rounded-md hover:bg-slate-50 text-slate-800 transition-colors cursor-pointer"
                >
                  استعراض ملف GitHub Actions YAML
                </button>
              </div>
            </div>
          </div>
        )}

        {section === 'portal2' && (
          <div className="max-w-4xl bg-white border border-slate-200 rounded-lg p-6 space-y-6">
            <div>
              <h1 className="text-xl font-bold text-slate-900 inline-flex items-center gap-2">
                <Globe className="w-5 h-5 text-[#0F6CBD]" />
                <span>آلية التعامل مع الاستراحة الثانية (http://30.10.10.10/)</span>
              </h1>
              <p className="text-sm text-slate-600 mt-2 leading-relaxed">
                عند فحص العنوانين <span className="font-mono text-xs">http://30.30.30.30:8096</span> و
                <span className="font-mono text-xs">http://30.10.10.10/</span> من خادم البناء السحابي،
                أرجع كلاهما <span className="font-mono text-xs">502 Bad Gateway</span> لأنهما عناوين شبكة
                داخلية محلية خاصة بمزود الإنترنت لديك ولا يمكن الوصول إليهما من خارج شبكتك.
              </p>
            </div>

            <div className="grid grid-cols-1 md:grid-cols-2 gap-5 border-t border-slate-200 pt-5">
              <div className="space-y-2">
                <h2 className="text-sm font-bold text-slate-900">1. أداة فحص البوابة داخل البرنامج</h2>
                <p className="text-sm text-slate-600 leading-relaxed">
                  بدلاً من افتراض أن الاستراحة الثانية تستخدم Emby أو اختراع API غير موجود، يحتوي
                  برنامج Windows على نافذة <strong>فحص البوابة (تشخيص آمن)</strong> تعمل مباشرة من
                  جهازك داخل شبكتك وتكشف الترويسات، نوع الخادم، نموذج الدخول، وهل الموقع فهرس
                  ملفات أم بوابة ويب — مع إخفاء جميع قيم الكوكيز وكلمات المرور.
                </p>
              </div>

              <div className="space-y-2">
                <h2 className="text-sm font-bold text-slate-900">2. متصفح البوابة المدمج (WebView2)</h2>
                <p className="text-sm text-slate-600 leading-relaxed">
                  يتيح لك تسجيل الدخول بحسابك بشكل طبيعي داخل صفحة{' '}
                  <span className="font-mono text-xs">http://30.10.10.10/</span>، ثم استيراد جلسة الدخول
                  بشكل مشفّر للمستكشف أو النقر على أي رابط تنزيل مصرح به ليُحوّل تلقائياً إلى مدير
                  التنزيلات الدفعية مع دعم الإيقاف والاستكمال وحفظه على القرص الخارجي.
                </p>
              </div>
            </div>

            <div className="border-t border-slate-200 pt-5 space-y-2">
              <h2 className="text-sm font-bold text-slate-900">
                المعلومات المطلوبة لإضافة موصّل مخصص (Native Connector) للاستراحة الثانية
              </h2>
              <p className="text-sm text-slate-600 leading-relaxed">
                إذا أردت عرض الأفلام والمسلسلات والمواسم والحلقات للاستراحة الثانية مباشرة داخل
                جدول المستكشف دون استخدام المتصفح المدمج، شغّل زر <strong>فحص البوابة</strong> من
                جهازك على شبكتك وأرسل التقرير التشخيصي الآمن (أو أخبرني بنوع النظام الظاهر في الصفحة
                مثل Jellyfin / Plex / فهرس ملفات / بوابة مخصصة، وطريقة تسجيل الدخول المستخدمة).
              </p>
            </div>

            <div className="pt-1 flex flex-wrap items-center gap-3">
              <button
                type="button"
                onClick={() => {
                  const inspectorFile = FILES.find(
                    (f) =>
                      f.relativePath ===
                      'src/EstirahaLibraryCopier.Core/Connectors/PortalInspectorService.cs',
                  );
                  if (inspectorFile) setSelectedPath(inspectorFile.path);
                  setSection('files');
                }}
                className="inline-flex items-center gap-2 px-4 py-2 text-xs font-semibold border border-slate-200 rounded-md hover:bg-slate-50 text-slate-800 cursor-pointer"
              >
                <Folder className="w-4 h-4 text-[#0F6CBD]" />
                <span>عرض كود PortalInspectorService.cs</span>
              </button>
              <button
                type="button"
                onClick={() => {
                  const windowFile = FILES.find(
                    (f) =>
                      f.relativePath ===
                      'src/EstirahaLibraryCopier.App/Views/PortalInspectorWindow.xaml.cs',
                  );
                  if (windowFile) setSelectedPath(windowFile.path);
                  setSection('files');
                }}
                className="inline-flex items-center gap-2 px-4 py-2 text-xs font-semibold border border-slate-200 rounded-md hover:bg-slate-50 text-slate-800 cursor-pointer"
              >
                <FileCode2 className="w-4 h-4 text-[#0F6CBD]" />
                <span>عرض كود PortalInspectorWindow.xaml.cs</span>
              </button>
            </div>
          </div>
        )}
      </main>
    </div>
  );
}
