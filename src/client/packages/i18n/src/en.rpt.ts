// English strings for Phase 13 (reports and the owner control panel). ar.rpt.ts must have the same keys.
export const rptEn = {
  rpt: {
    title: 'Reports',
    choose: 'Choose a report',
    groups: { sales: 'Sales', stock: 'Stock and phones', repairs: 'Repairs and technicians', parties: 'Customers and suppliers', accounts: 'Accounts and VAT', owner: 'Across the branches' },
    from: 'From', to: 'To', asAt: 'At the end of', search: 'Search', searchHelp: 'IMEI, serial, item or SKU',
    branch: 'Branch', allBranches: 'All my branches (consolidated)', run: 'Show', total: 'Total',
    empty: 'Nothing to show for this choice.',
    shown: 'Showing the first {shown} of {count} rows. The totals cover every row; export to Excel for all of them.',
    truncated: 'This report has more than {count} rows: narrow the dates or the search.',
    export: { pdf: 'PDF', xlsx: 'Excel', csv: 'CSV', print: 'Print', saved: '{name} downloaded.', none: 'Exporting needs the RPT.EXPORT permission.' },
    asOf: {
      title: 'Data as of', live: 'live', nothingYet: 'nothing received yet', at: 'as of {at}',
      help: 'Branches kept on this server are live. A branch with its own server is shown as far as head office has received and applied everything it recorded.',
      waiting: '{n} changes waiting at the branch', failed: '{n} changes could not be applied',
    },
    check: { title: 'Check the report figures', run: 'Check', clean: 'The report figures match the documents.', differences: '{n} differences found.', rebuild: 'Rebuild the report figures', rebuilt: 'Rebuilt: {n} branch-days.' },
  },
  owner: {
    title: 'Owner control panel',
    today: 'Today {date}', month: 'This month from {date}',
    kpi: {
      salesToday: 'Sales today', invoicesToday: 'Invoices today', salesMonth: 'Sales this month', profitMonth: 'Gross profit this month',
      repairsInWork: 'Repairs in work', repairsReady: 'Ready to collect', stockValue: 'Stock value', receivable: 'Customers owe', tradeInsMonth: 'Trade-ins this month',
    },
    branches: 'Branch comparison', allBranches: 'All branches',
    alerts: 'Needs your attention', noAlerts: 'Nothing needs your attention.',
    severity: { critical: 'Urgent', warning: 'Check', info: 'For information' },
    open: 'Open', reports: 'All reports', drill: 'Sales by category for {branch}',
  },
};
