// النصوص العربية للمرحلة 13 (التقارير ولوحة تحكم المالك). يجب أن تطابق مفاتيح en.rpt.ts.
import type { rptEn } from './en.rpt';

export const rptAr: typeof rptEn = {
  rpt: {
    title: 'التقارير',
    choose: 'اختر تقريرًا',
    groups: { sales: 'المبيعات', stock: 'المخزون والهواتف', repairs: 'الصيانة والفنيون', parties: 'العملاء والموردون', accounts: 'الحسابات والضريبة', owner: 'على مستوى الفروع' },
    from: 'من', to: 'إلى', asAt: 'في نهاية يوم', search: 'بحث', searchHelp: 'IMEI أو الرقم التسلسلي أو الصنف أو رمزه',
    branch: 'الفرع', allBranches: 'كل فروعي (موحد)', run: 'عرض', total: 'الإجمالي',
    empty: 'لا توجد بيانات لهذا الاختيار.',
    shown: 'يُعرض أول {shown} من {count} صف. الإجماليات تشمل كل الصفوف؛ صدّر إلى Excel للحصول عليها كلها.',
    truncated: 'في هذا التقرير أكثر من {count} صف: ضيّق التواريخ أو البحث.',
    export: { pdf: 'ملف PDF', xlsx: 'ملف Excel', csv: 'ملف CSV', print: 'طباعة', saved: 'تم تنزيل {name}.', none: 'التصدير يحتاج إلى صلاحية RPT.EXPORT.' },
    asOf: {
      title: 'البيانات حتى', live: 'مباشر', nothingYet: 'لم تصل بيانات بعد', at: 'حتى {at}',
      help: 'الفروع المحفوظة على هذا الخادم مباشرة. الفرع الذي له خادمه يظهر حتى آخر ما استلمه المكتب الرئيسي وطبّقه من كل ما سجّله الفرع.',
      waiting: '{n} تغييرًا بانتظار الإرسال من الفرع', failed: 'تعذر تطبيق {n} تغييرًا',
    },
    check: { title: 'فحص أرقام التقارير', run: 'افحص', clean: 'أرقام التقارير مطابقة للمستندات.', differences: 'وُجد {n} اختلافًا.', rebuild: 'أعد بناء أرقام التقارير', rebuilt: 'أُعيد البناء: {n} يومًا لفرع.' },
  },
  owner: {
    title: 'لوحة تحكم المالك',
    today: 'اليوم {date}', month: 'هذا الشهر منذ {date}',
    kpi: {
      salesToday: 'مبيعات اليوم', invoicesToday: 'فواتير اليوم', salesMonth: 'مبيعات الشهر', profitMonth: 'إجمالي ربح الشهر',
      repairsInWork: 'صيانة قيد العمل', repairsReady: 'جاهزة للاستلام', stockValue: 'قيمة المخزون', receivable: 'مستحق على العملاء', tradeInsMonth: 'استبدال هذا الشهر',
    },
    branches: 'مقارنة الفروع', allBranches: 'كل الفروع',
    alerts: 'يحتاج انتباهك', noAlerts: 'لا شيء يحتاج انتباهك.',
    severity: { critical: 'عاجل', warning: 'للمراجعة', info: 'للعلم' },
    open: 'فتح', reports: 'كل التقارير', drill: 'المبيعات حسب الفئة للفرع {branch}',
  },
};
