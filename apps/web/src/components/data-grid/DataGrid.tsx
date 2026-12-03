import {
  flexRender,
  getCoreRowModel,
  getExpandedRowModel,
  getFilteredRowModel,
  getGroupedRowModel,
  getSortedRowModel,
  sortingFns,
  useReactTable,
  type Column,
  type ColumnDef,
  type ColumnFiltersState,
  type GroupingState,
  type RowSelectionState,
  type SortingFn,
  type SortingState,
} from "@tanstack/react-table";
import { formatMoney } from "@/lib/amount";
import { registerGridToolbarSlots } from "@/components/data-grid/toolbarSlots";
import { ArrowDown, ArrowUp, ArrowUpDown, ChevronDown, ChevronRight, Columns3, Download } from "lucide-react";
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { useIntl } from "react-intl";
import { useNavigate } from "react-router-dom";

import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { formatIfIsoDate, formatNumber } from "@/lib/format";
import { cn } from "@/lib/utils";
import "@/components/data-grid/types";
import { ROW_LINK_CLASS, rowLinkProps } from "@/components/data-grid/rowLink";
import { useColumnVisibility } from "@/components/data-grid/useColumnVisibility";
import { useDataGridUrlState } from "@/components/data-grid/useDataGridUrlState";

const albanianCollator = new Intl.Collator("sq", { numeric: true, sensitivity: "base" });

const localeSortingFn: SortingFn<object> = (rowA, rowB, columnId) => {
  const a = rowA.getValue(columnId);
  const b = rowB.getValue(columnId);
  if (typeof a === "string" && typeof b === "string") return albanianCollator.compare(a, b);
  return sortingFns.basic(rowA, rowB, columnId);
};

const SELECT_COLUMN_ID = "__select";
const NOWRAP_COLUMN = /^(date|time|due|from|to|until|expires|expiry|at)$|[a-z](Date|Time|At|Due|From|To|Until|On|Expiry)$/;
const ORDINAL_COLUMN_ID = "__ordinal";
const ACTIONS_COLUMN_ID = "__actions";
const ROW_HEIGHT_CLASS = "h-[30px]";
const SEARCH_DEBOUNCE_MS = 300;

export interface DataGridProps<TData extends object> {
  gridId: string;
  columns: ColumnDef<TData>[];
  data: TData[];
  rowCount: number;
  isLoading?: boolean;
  getRowId?: (row: TData, index: number) => string;
  defaultPageSize?: number;
  pageSizeOptions?: number[];
  enableRowSelection?: boolean;
  onSelectedRowsChange?: (rows: TData[]) => void;
  getRowClassName?: (row: TData) => string | undefined;
  /** Opens a record when its row is clicked. Clicks on buttons/links/inputs inside the row are ignored. */
  onRowClick?: (row: TData) => void;
  getRowLink?: (row: TData) => string | null;
  enableGlobalFilter?: boolean;
  globalFilterPlaceholder?: string;
  emptyMessage?: string;
  /** UI/UX round 2026-11-24: the next step shown under the empty message (e.g. a "New invoice" button). */
  emptyAction?: ReactNode;
  exportFileName?: string;
  onExportAll?: () => void | Promise<unknown>;
  // manualFiltering/manualSorting/manualGrouping default true: column filters, header-click sort,
  // and group-by only write to the URL, they never reorder/hide the `data` prop as given. Pass
  // false only when `data` is guaranteed to hold the full dataset the consumer cares about (e.g. a
  // small, fully-loaded register) — otherwise these controls would silently transform just the
  // current page instead of the real backing data, per the endpoint's own paging contract.
  manualFiltering?: boolean;
  manualSorting?: boolean;
  manualGrouping?: boolean;
  footerRow?: { label: string; cells: Record<string, ReactNode> };
  /** Client request 2026-11-24: small buttons at the end of each row (open, PDF, post, pay…). */
  rowActions?: (row: TData) => ReactNode;
  /**
   * Buttons shown beside "N selected" while rows are selected (needs enableRowSelection).
   * `clear` unticks every row, e.g. after the action ran.
   */
  bulkActions?: (rows: TData[], clear: () => void) => ReactNode;
}

function columnLabel<TData>(column: Column<TData, unknown>): string {
  const meta = column.columnDef.meta;
  if (meta?.headerLabel) return meta.headerLabel;
  if (typeof column.columnDef.header === "string") return column.columnDef.header;
  return column.id;
}

export function DataGrid<TData extends object>({
  gridId,
  columns,
  data,
  rowCount,
  isLoading = false,
  getRowId,
  defaultPageSize = 50,
  pageSizeOptions = [25, 50, 100, 200],
  enableRowSelection = false,
  onSelectedRowsChange,
  getRowClassName,
  onRowClick,
  getRowLink,
  enableGlobalFilter = false,
  globalFilterPlaceholder,
  emptyMessage,
  emptyAction,
  exportFileName,
  onExportAll,
  manualFiltering = true,
  manualSorting = true,
  manualGrouping = true,
  footerRow,
  rowActions,
  bulkActions,
}: DataGridProps<TData>) {
  const intl = useIntl();
  const navigate = useNavigate();
  const urlState = useDataGridUrlState(gridId, defaultPageSize);
  // The list's filter ribbon renders into these (components/data-grid/toolbarSlots).
  const [controlsSlot, setControlsSlot] = useState<HTMLDivElement | null>(null);
  const [chipsSlot, setChipsSlot] = useState<HTMLDivElement | null>(null);
  useEffect(() => {
    if (!controlsSlot || !chipsSlot) return;
    return registerGridToolbarSlots(gridId, { controls: controlsSlot, chips: chipsSlot });
  }, [gridId, controlsSlot, chipsSlot]);
  const [columnVisibility, setColumnVisibility] = useColumnVisibility(gridId);
  const [rowSelection, setRowSelection] = useState<RowSelectionState>({});
  const [columnsPanelOpen, setColumnsPanelOpen] = useState(false);
  const columnsPanelRef = useRef<HTMLDivElement>(null);
  const [exportPanelOpen, setExportPanelOpen] = useState(false);
  const exportPanelRef = useRef<HTMLDivElement>(null);
  const [searchDraft, setSearchDraft] = useState(urlState.globalFilter);

  useEffect(() => {
    setSearchDraft(urlState.globalFilter);
  }, [urlState.globalFilter]);

  useEffect(() => {
    if (searchDraft === urlState.globalFilter) return;
    const timeout = setTimeout(() => urlState.setGlobalFilter(searchDraft), SEARCH_DEBOUNCE_MS);
    return () => clearTimeout(timeout);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [searchDraft]);

  useEffect(() => {
    setRowSelection({});
  }, [gridId, urlState.page, urlState.pageSize, urlState.globalFilter]);

  useEffect(() => {
    if (!columnsPanelOpen) return;
    function handleClickOutside(event: MouseEvent) {
      if (columnsPanelRef.current && !columnsPanelRef.current.contains(event.target as Node)) {
        setColumnsPanelOpen(false);
      }
    }
    document.addEventListener("mousedown", handleClickOutside);
    return () => document.removeEventListener("mousedown", handleClickOutside);
  }, [columnsPanelOpen]);

  useEffect(() => {
    if (!exportPanelOpen) return;
    function handleClickOutside(event: MouseEvent) {
      if (exportPanelRef.current && !exportPanelRef.current.contains(event.target as Node)) {
        setExportPanelOpen(false);
      }
    }
    document.addEventListener("mousedown", handleClickOutside);
    return () => document.removeEventListener("mousedown", handleClickOutside);
  }, [exportPanelOpen]);

  const finalColumns = useMemo<ColumnDef<TData>[]>(() => {
    const ordinalColumn: ColumnDef<TData> = {
      id: ORDINAL_COLUMN_ID,
      header: "",
      enableSorting: false,
      enableColumnFilter: false,
      enableGrouping: false,
      enableHiding: false,
      cell: ({ row }) => (
        <span className="font-mono text-[10px] text-muted-foreground">
          {(urlState.page - 1) * urlState.pageSize + row.index + 1}
        </span>
      ),
    };
    const actionsColumn: ColumnDef<TData>[] = rowActions
      ? [{
          id: ACTIONS_COLUMN_ID,
          header: "",
          enableSorting: false,
          enableColumnFilter: false,
          enableGrouping: false,
          enableHiding: false,
          cell: ({ row }) => <div className="flex justify-end gap-0.5 whitespace-nowrap" data-row-actions="">{rowActions(row.original)}</div>,
        }]
      : [];
    if (!enableRowSelection) return [ordinalColumn, ...columns, ...actionsColumn];
    const selectionColumn: ColumnDef<TData> = {
      id: SELECT_COLUMN_ID,
      enableSorting: false,
      enableColumnFilter: false,
      enableGrouping: false,
      enableHiding: false,
      header: ({ table }) => (
        <Checkbox
          className="size-3.5"
          aria-label={intl.formatMessage({ id: "dataGrid.selectAll" })}
          checked={table.getIsAllPageRowsSelected()}
          onChange={table.getToggleAllPageRowsSelectedHandler()}
        />
      ),
      cell: ({ row }) => (
        <Checkbox
          className="size-3.5"
          aria-label={intl.formatMessage({ id: "dataGrid.selectRow" })}
          checked={row.getIsSelected()}
          disabled={!row.getCanSelect()}
          onChange={row.getToggleSelectedHandler()}
        />
      ),
    };
    return [ordinalColumn, selectionColumn, ...columns, ...actionsColumn];
  }, [columns, enableRowSelection, intl, urlState.page, urlState.pageSize, rowActions]);

  const sorting: SortingState = useMemo(
    () => (urlState.sort ? [{ id: urlState.sort.id, desc: urlState.sort.desc }] : []),
    [urlState.sort],
  );
  const columnFilters: ColumnFiltersState = useMemo(
    () => Object.entries(urlState.columnFilters).map(([id, value]) => ({ id, value })),
    [urlState.columnFilters],
  );
  const grouping: GroupingState = useMemo(() => (urlState.groupBy ? [urlState.groupBy] : []), [urlState.groupBy]);

  function resolveRowId(row: TData, index: number): string {
    return getRowId ? getRowId(row, index) : String(index);
  }

  const table = useReactTable<TData>({
    data,
    columns: finalColumns,
    defaultColumn: {
      sortingFn: localeSortingFn as never,
      cell: (info) => {
        const value = info.getValue();
        const formatted = formatIfIsoDate(value);
        if (formatted !== undefined) return formatted;
        if (typeof value === "number" && info.column.columnDef.meta?.numeric) return formatNumber(value);
        return value === null || value === undefined ? null : String(value);
      },
    },
    state: {
      sorting,
      columnFilters,
      globalFilter: urlState.globalFilter,
      columnVisibility,
      rowSelection,
      grouping,
    },
    initialState: { expanded: true },
    manualPagination: true,
    pageCount: Math.max(1, Math.ceil(rowCount / urlState.pageSize)),
    enableRowSelection,
    getRowId: getRowId ? (row, index) => getRowId(row, index) : undefined,
    globalFilterFn: "includesString",
    onColumnVisibilityChange: setColumnVisibility,
    onGlobalFilterChange: (updater) => {
      const next = typeof updater === "function" ? updater(urlState.globalFilter) : updater;
      urlState.setGlobalFilter(next ?? "");
    },
    onRowSelectionChange: (updater) => {
      setRowSelection((old) => {
        const next = typeof updater === "function" ? updater(old) : updater;
        if (onSelectedRowsChange) {
          const selectedIds = new Set(Object.keys(next).filter((id) => next[id]));
          const selectedRows = data.filter((row, index) => selectedIds.has(resolveRowId(row, index)));
          onSelectedRowsChange(selectedRows);
        }
        return next;
      });
    },
    getCoreRowModel: getCoreRowModel(),
    ...(manualFiltering ? {} : { getFilteredRowModel: getFilteredRowModel() }),
    ...(manualSorting ? {} : { getSortedRowModel: getSortedRowModel() }),
    ...(manualGrouping ? {} : { getGroupedRowModel: getGroupedRowModel(), getExpandedRowModel: getExpandedRowModel() }),
  });

  function handleSortClick(columnId: string) {
    if (!urlState.sort || urlState.sort.id !== columnId) {
      urlState.setSort({ id: columnId, desc: false });
    } else if (!urlState.sort.desc) {
      urlState.setSort({ id: columnId, desc: true });
    } else {
      urlState.setSort(null);
    }
  }

  const groupableColumns = table.getAllLeafColumns().filter((column) => column.id !== SELECT_COLUMN_ID && column.getCanGroup());
  const hideableColumns = table.getAllLeafColumns().filter((column) => column.getCanHide());
  const hasAggregatedColumn = table
    .getAllLeafColumns()
    .some((column) => column.columnDef.meta?.footerAggregate === "sum" || column.columnDef.meta?.footerAggregate === "count");
  const anyFilterable = table.getAllLeafColumns().some((column) => column.getCanFilter());

  const rows = table.getRowModel().rows;
  const visibleColumnCount = table.getVisibleLeafColumns().length;
  const firstDataColumnId = table
    .getVisibleLeafColumns()
    .find((column) => column.id !== SELECT_COLUMN_ID && column.id !== ORDINAL_COLUMN_ID)?.id;
  const totalPages = Math.max(1, Math.ceil(rowCount / urlState.pageSize));
  const rangeFrom = rowCount === 0 ? 0 : urlState.skip + 1;
  const rangeTo = Math.min(rowCount, urlState.skip + urlState.pageSize);
  const selectedCount = Object.values(rowSelection).filter(Boolean).length;

  return (
    <div className="space-y-2">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <div ref={setControlsSlot} className="contents" />
          {enableGlobalFilter && (
            <Input
              className="h-8 w-56 text-xs"
              data-grid-search=""
              aria-label={globalFilterPlaceholder ?? intl.formatMessage({ id: "dataGrid.search" })}
              placeholder={globalFilterPlaceholder ?? intl.formatMessage({ id: "dataGrid.search" })}
              value={searchDraft}
              onChange={(event) => setSearchDraft(event.target.value)}
            />
          )}
          {enableRowSelection && selectedCount > 0 && (
            <div className="flex flex-wrap items-center gap-2" data-testid="grid-bulk-actions">
              <span className="text-xs text-muted-foreground">
                {intl.formatMessage({ id: "dataGrid.selectedCount" }, { count: selectedCount })}
              </span>
              <Button
                type="button"
                size="sm"
                variant="outline"
                className="h-7 text-xs"
                onClick={() =>
                  void import("@/components/data-grid/exportToExcel").then(({ exportTableToExcel }) =>
                    exportTableToExcel(table, exportFileName ?? gridId, true),
                  )
                }
              >
                {intl.formatMessage({ id: "dataGrid.exportSelected" })}
              </Button>
              {bulkActions?.(table.getSelectedRowModel().rows.map((r) => r.original), () => {
                setRowSelection({});
                onSelectedRowsChange?.([]);
              })}
            </div>
          )}
        </div>
        <div className="flex flex-wrap items-center gap-2">
          {groupableColumns.length > 0 && (
            <Select
              className="h-8 w-auto text-xs"
              value={urlState.groupBy ?? ""}
              onValueChange={(v) => urlState.setGroupBy(v || null)}
              aria-label={intl.formatMessage({ id: "dataGrid.groupBy" })}
              options={[
                { value: "", label: intl.formatMessage({ id: "dataGrid.noGrouping" }) },
                ...groupableColumns.map((column) => ({
                  value: column.id,
                  label: intl.formatMessage({ id: "dataGrid.groupByColumn" }, { column: columnLabel(column) }),
                })),
              ]}
            />
          )}
          <div className="relative" ref={columnsPanelRef}>
            <Button type="button" variant="outline" size="sm" className="h-8 text-xs" onClick={() => setColumnsPanelOpen((open) => !open)}>
              <Columns3 className="size-3.5" />
              {intl.formatMessage({ id: "dataGrid.columns" })}
            </Button>
            {columnsPanelOpen && (
              <div className="absolute right-0 z-30 mt-1 w-56 rounded-md border bg-popover p-2 shadow-md">
                {hideableColumns.map((column) => (
                  <label key={column.id} className="flex items-center gap-2 rounded px-1 py-1 text-xs hover:bg-accent">
                    <Checkbox
                      checked={column.getIsVisible()}
                      onChange={column.getToggleVisibilityHandler()}
                    />
                    {columnLabel(column)}
                  </label>
                ))}
              </div>
            )}
          </div>
          <div className="relative" ref={exportPanelRef}>
            <Button
              type="button"
              variant="outline"
              size="sm"
              className="h-8 text-xs"
              onClick={() => setExportPanelOpen((open) => !open)}
            >
              <Download className="size-3.5" />
              {intl.formatMessage({ id: "dataGrid.export" })}
            </Button>
            {exportPanelOpen && (
              <div className="absolute right-0 z-30 mt-1 w-64 rounded-md border bg-popover p-1 shadow-md">
                <button
                  type="button"
                  className="flex w-full items-center gap-2 rounded px-2 py-1.5 text-xs hover:bg-accent"
                  onClick={() => {
                    setExportPanelOpen(false);
                    void import("@/components/data-grid/exportToExcel").then(({ exportTableToExcel }) =>
                      exportTableToExcel(table, exportFileName ?? gridId),
                    );
                  }}
                >
                  {intl.formatMessage({ id: "dataGrid.exportExcel" })}
                </button>
                <button
                  type="button"
                  className="flex w-full items-center gap-2 rounded px-2 py-1.5 text-xs hover:bg-accent"
                  onClick={() => {
                    setExportPanelOpen(false);
                    void import("@/components/data-grid/exportToExcel").then(({ exportTableToCsv }) =>
                      exportTableToCsv(table, exportFileName ?? gridId),
                    );
                  }}
                >
                  {intl.formatMessage({ id: "dataGrid.exportCsv" })}
                </button>
                {onExportAll && (
                  <button
                    type="button"
                    className="flex w-full items-center gap-2 rounded px-2 py-1.5 text-xs font-medium hover:bg-accent"
                    onClick={() => {
                      setExportPanelOpen(false);
                      void onExportAll();
                    }}
                  >
                    {intl.formatMessage({ id: "dataGrid.exportAllMatching" })}
                  </button>
                )}
              </div>
            )}
          </div>
        </div>
      </div>

      <div ref={setChipsSlot} className="empty:hidden" />
      <div className="overflow-hidden rounded-lg border">
        <Table className="text-[13px] [font-variant-numeric:tabular-nums]">
          <TableHeader>
            {table.getHeaderGroups().map((headerGroup) => (
              <TableRow key={headerGroup.id} className={cn(ROW_HEIGHT_CLASS, "hover:bg-transparent")}>
                {headerGroup.headers.map((header) => {
                  const canSort = header.column.getCanSort();
                  const isSorted = urlState.sort?.id === header.column.id ? urlState.sort : null;
                  const numeric = header.column.columnDef.meta?.numeric;
                  return (
                    <TableHead
                      key={header.id}
                      className={cn(
                        ROW_HEIGHT_CLASS,
                        "py-1",
                        numeric && "text-right",
                        header.column.id === SELECT_COLUMN_ID && "w-9",
                        header.column.id === ORDINAL_COLUMN_ID && "w-7",
                        header.column.id === ACTIONS_COLUMN_ID && "right-0",
                      )}
                    >
                      {header.isPlaceholder ? null : canSort ? (
                        <button
                          type="button"
                          className={cn("inline-flex items-center gap-1 font-medium hover:text-foreground", numeric && "flex-row-reverse")}
                          onClick={() => handleSortClick(header.column.id)}
                        >
                          {flexRender(header.column.columnDef.header, header.getContext())}
                          {isSorted ? (
                            isSorted.desc ? <ArrowDown className="size-3" /> : <ArrowUp className="size-3" />
                          ) : (
                            <ArrowUpDown className="size-3 opacity-30" />
                          )}
                        </button>
                      ) : (
                        flexRender(header.column.columnDef.header, header.getContext())
                      )}
                    </TableHead>
                  );
                })}
              </TableRow>
            ))}
            {anyFilterable && !isLoading && (
              <TableRow className={cn("h-7", "hover:bg-transparent")}>
                {table.getFlatHeaders().map((header) => (
                  <TableHead key={`${header.id}-filter`} className="h-7 py-1">
                    {header.column.getCanFilter() ? (
                      <Input
                        className="h-[18px] rounded-[3px] px-1.5 text-[10.5px] shadow-none"
                        value={urlState.columnFilters[header.column.id] ?? ""}
                        placeholder={intl.formatMessage({ id: "dataGrid.filterPlaceholder" })}
                        onChange={(event) => urlState.setColumnFilter(header.column.id, event.target.value)}
                      />
                    ) : null}
                  </TableHead>
                ))}
              </TableRow>
            )}
          </TableHeader>
          <TableBody>
            {isLoading ? (
              Array.from({ length: urlState.pageSize }).map((_, rowIndex) => (
                <TableRow key={`skeleton-${rowIndex}`} className={ROW_HEIGHT_CLASS}>
                  {Array.from({ length: visibleColumnCount }).map((__, cellIndex) => (
                    <TableCell key={`skeleton-cell-${cellIndex}`} className={cn(ROW_HEIGHT_CLASS, "py-1")}>
                      <div className="h-3 w-3/4 animate-pulse rounded bg-muted" />
                    </TableCell>
                  ))}
                </TableRow>
              ))
            ) : rows.length === 0 ? (
              <TableRow className={ROW_HEIGHT_CLASS}>
                <TableCell colSpan={visibleColumnCount} className="py-4 text-center text-muted-foreground">
                  {emptyMessage ?? intl.formatMessage({ id: "dataGrid.noResults" })}
                  {emptyAction && <div className="mt-2 flex justify-center gap-2" data-testid="grid-empty-action">{emptyAction}</div>}
                </TableCell>
              </TableRow>
            ) : (
              rows.map((row, rowIndex) => {
                const rowLinkPath = getRowLink && !row.getIsGrouped() ? getRowLink(row.original) : null;
                const linkProps = rowLinkPath ? rowLinkProps(rowLinkPath, navigate) : null;
                return (
                <TableRow
                  key={row.id}
                  {...linkProps}
                  className={cn(
                    ROW_HEIGHT_CLASS,
                    rowIndex % 2 === 1 && "bg-zebra",
                    getRowClassName?.(row.original),
                    row.getIsSelected() && "bg-row-selected shadow-[inset_3px_0_0_var(--primary)]",
                    onRowClick && !row.getIsGrouped() && "cursor-pointer",
                    rowLinkPath && ROW_LINK_CLASS,
                  )}
                  onClick={
                    linkProps
                      ? linkProps.onClick
                      : onRowClick && !row.getIsGrouped()
                      ? (event) => {
                          if ((event.target as HTMLElement).closest("button, a, input, select, label")) return;
                          onRowClick(row.original);
                        }
                      : undefined
                  }
                >
                  {row.getVisibleCells().map((cell) => {
                    const numeric = cell.column.columnDef.meta?.numeric;
                    const isOrdinal = cell.column.id === ORDINAL_COLUMN_ID;
                    if (cell.getIsPlaceholder() || cell.getIsAggregated()) {
                      return <TableCell key={cell.id} className={cn(ROW_HEIGHT_CLASS, "py-1")} />;
                    }
                    if (row.getIsGrouped() && cell.column.id === row.groupingColumnId) {
                      return (
                        <TableCell key={cell.id} className={cn(ROW_HEIGHT_CLASS, "py-1")}>
                          <button
                            type="button"
                            className="inline-flex items-center gap-1 font-medium"
                            onClick={row.getToggleExpandedHandler()}
                          >
                            {row.getIsExpanded() ? <ChevronDown className="size-3.5" /> : <ChevronRight className="size-3.5" />}
                            {flexRender(cell.column.columnDef.cell, cell.getContext())}
                            <span className="text-xs text-muted-foreground">({row.subRows.length})</span>
                          </button>
                        </TableCell>
                      );
                    }
                    if (row.getIsGrouped()) {
                      return <TableCell key={cell.id} className={cn(ROW_HEIGHT_CLASS, "py-1")} />;
                    }
                    return (
                      <TableCell
                        key={cell.id}
                        className={cn(
                          ROW_HEIGHT_CLASS,
                          "py-1",
                          numeric && "text-right tabular-nums",
                          (numeric || NOWRAP_COLUMN.test(cell.column.id)) && "whitespace-nowrap",
                          isOrdinal && "w-7 text-center no-underline",
                          cell.column.id === ACTIONS_COLUMN_ID && "sticky right-0 z-[5] bg-background shadow-[-1px_0_0_var(--grid-rule)]",
                        )}
                      >
                        {flexRender(cell.column.columnDef.cell, cell.getContext())}
                      </TableCell>
                    );
                  })}
                </TableRow>
                );
              })
            )}
          </TableBody>
          {!isLoading && footerRow && rows.length > 0 && (
            <tfoot>
              <tr className="h-8 border-t border-t-grid-header-border bg-totals text-totals-foreground font-semibold">
                {table.getVisibleLeafColumns().map((column) => {
                  if (column.id === SELECT_COLUMN_ID || column.id === ORDINAL_COLUMN_ID) {
                    return <td key={column.id} className="h-8 py-1" />;
                  }
                  const cell = footerRow.cells[column.id];
                  if (cell !== undefined) {
                    return (
                      <td key={column.id} className="h-8 px-2 py-1 text-right tabular-nums">
                        {cell}
                      </td>
                    );
                  }
                  const isFirstDataColumn = column.id === firstDataColumnId;
                  return (
                    <td key={column.id} className="h-8 px-2 py-1">
                      {isFirstDataColumn ? footerRow.label : null}
                    </td>
                  );
                })}
              </tr>
            </tfoot>
          )}
          {!isLoading && !footerRow && hasAggregatedColumn && rows.length > 0 && (
            <tfoot>
              <tr className="h-8 border-t border-t-grid-header-border bg-totals text-totals-foreground font-semibold">
                {table.getVisibleLeafColumns().map((column) => {
                  if (column.id === SELECT_COLUMN_ID || column.id === ORDINAL_COLUMN_ID) {
                    return <td key={column.id} className="h-8 py-1" />;
                  }
                  const meta = column.columnDef.meta;
                  const isFirstDataColumn = column.id === firstDataColumnId;
                  if (meta?.footerAggregate === "sum" || meta?.footerAggregate === "count") {
                    const aggregate = rows.reduce((total, row) => {
                      if (row.getIsGrouped()) return total;
                      if (meta.footerAggregate === "count") return total + 1;
                      const value = row.getValue(column.id);
                      return typeof value === "number" ? total + value : total;
                    }, 0);
                    return (
                      <td key={column.id} className="h-8 px-2 py-1 text-right tabular-nums">
                        {meta.footerAggregate === "count"
                          ? aggregate
                          : formatMoney(aggregate)}
                      </td>
                    );
                  }
                  return (
                    <td key={column.id} className="h-8 px-2 py-1 text-totals-foreground/70">
                      {isFirstDataColumn ? intl.formatMessage({ id: "dataGrid.pageTotal" }) : null}
                    </td>
                  );
                })}
              </tr>
            </tfoot>
          )}
        </Table>
      </div>

      <div className="flex flex-wrap items-center justify-between gap-2 text-xs text-muted-foreground">
        <span>
          {rowCount === 0
            ? intl.formatMessage({ id: "dataGrid.noResults" })
            : intl.formatMessage({ id: "dataGrid.range" }, { from: rangeFrom, to: rangeTo, total: rowCount })}
        </span>
        <div className="flex items-center gap-2">
          <Select
            className="h-7 w-auto text-xs"
            value={String(urlState.pageSize)}
            onValueChange={(v) => urlState.setPageSize(Number(v))}
            aria-label={intl.formatMessage({ id: "dataGrid.rowsPerPage" })}
            options={pageSizeOptions.map((size) => ({
              value: String(size),
              label: intl.formatMessage({ id: "dataGrid.rowsPerPageOption" }, { count: size }),
            }))}
          />
          <Button
            type="button"
            variant="outline"
            size="sm"
            className="h-7 text-xs"
            disabled={urlState.page <= 1}
            onClick={() => urlState.setPage(urlState.page - 1)}
          >
            {intl.formatMessage({ id: "dataGrid.previous" })}
          </Button>
          <span>{intl.formatMessage({ id: "dataGrid.pageOf" }, { current: urlState.page, total: totalPages })}</span>
          <Button
            type="button"
            variant="outline"
            size="sm"
            className="h-7 text-xs"
            disabled={urlState.page >= totalPages}
            onClick={() => urlState.setPage(urlState.page + 1)}
          >
            {intl.formatMessage({ id: "dataGrid.next" })}
          </Button>
        </div>
      </div>
    </div>
  );
}
