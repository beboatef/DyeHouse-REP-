import { useRef, useState } from "react";
import { Link } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { CustomersApi, ItemsApi, RawMessagesApi, WarehousesApi } from "@/api/client";
import type { RawMessage } from "@/api/client";
import { PageHeader, Card, Button, Input, Select, Badge, SearchInput } from "@/components/ui";
import { ExportButtons } from "@/components/ExportButtons";
import { RawMessagesExports } from "@/api/exports";
import { useI18n } from "@/i18n";

type LineDraft = {
  itemId: string;
  quantityKg: string;
  quantityMeter: string;
  pieceCount: string;
  color: string;
  notes: string;
};
type RejectionDraft = { kg: string; meter: string };

const emptyLine = (): LineDraft => ({ itemId: "", quantityKg: "", quantityMeter: "", pieceCount: "", color: "", notes: "" });

const inspectionTone: Record<string, "yellow" | "green" | "red"> = {
  PendingInspection: "yellow",
  Accepted: "green",
  AcceptedWithNotes: "green",
  Rejected: "red"
};
const inspectionKey: Record<string, string> = {
  PendingInspection: "raw.inspection.pending",
  Accepted: "raw.inspection.accepted",
  AcceptedWithNotes: "raw.inspection.acceptedWithNotes",
  Rejected: "raw.inspection.rejected"
};

const num = (v: string) => (v ? Number(v) : undefined);

export default function RawMessagesPage() {
  const { t, pick } = useI18n();
  const qc = useQueryClient();
  const [showForm, setShowForm] = useState(false);
  const [customerId, setCustomerId] = useState("");
  const [warehouseId, setWarehouseId] = useState("");
  const [receiptDate, setReceiptDate] = useState(new Date().toISOString().slice(0, 10));
  const [notes, setNotes] = useState("");
  const [lines, setLines] = useState<LineDraft[]>([emptyLine()]);
  const [error, setError] = useState<string | null>(null);
  const [search, setSearch] = useState("");

  // Idempotency token for the receiving confirmation (spec section 5): re-sending the SAME
  // token returns the receipt that was already posted instead of writing the physical
  // delivery into stock twice. A fresh token is minted after each successful post.
  const requestId = useRef<string>(crypto.randomUUID());

  // Receiving inspection is recorded information, never a blocking approval step
  // (spec section 9) - so it lives in its own inline panel on each receipt.
  const [inspectionFor, setInspectionFor] = useState<string | null>(null);
  const [inspectionResult, setInspectionResult] = useState<"AcceptedWithNotes" | "Rejected">("AcceptedWithNotes");
  const [inspectionNotes, setInspectionNotes] = useState("");
  const [rejections, setRejections] = useState<Record<string, RejectionDraft>>({});
  const [inspectionError, setInspectionError] = useState<string | null>(null);

  // Correcting a receipt entered in error (wrong customer, item or warehouse) is a
  // cancellation with a mandatory reason - never an edit and never a delete. The
  // receipt must still be untouched; the backend refuses otherwise and says why.
  const [cancelFor, setCancelFor] = useState<string | null>(null);
  const [cancelReason, setCancelReason] = useState("");
  const [cancelError, setCancelError] = useState<string | null>(null);

  const { data: customers } = useQuery({ queryKey: ["customers", "active"], queryFn: () => CustomersApi.list({ activeOnly: true }) });
  const { data: items } = useQuery({ queryKey: ["items", "active"], queryFn: () => ItemsApi.list({ activeOnly: true }) });
  const { data: warehouses } = useQuery({ queryKey: ["warehouses", "raw"], queryFn: () => WarehousesApi.list({ kind: "RawMaterial" }) });
  const { data: messages, isLoading } = useQuery({ queryKey: ["raw-messages"], queryFn: () => RawMessagesApi.list() });

  const searchTerm = search.trim().toLocaleLowerCase();
  const visibleMessages = (messages ?? []).filter((message) => {
    if (!searchTerm) return true;
    return [message.messageNumber, message.customerCode, message.customerName, message.warehouseName]
      .some((value) => value?.toLocaleLowerCase().includes(searchTerm));
  });

  const createMutation = useMutation({
    mutationFn: RawMessagesApi.create,
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ["raw-messages"] });
      qc.invalidateQueries({ queryKey: ["stock-traceability"] });
      setShowForm(false);
      setLines([emptyLine()]);
      setNotes("");
      setError(null);
      requestId.current = crypto.randomUUID();
    },
    onError: (err: ApiErrorLike) => setError(err?.response?.data?.title ?? t("common.error"))
  });

  const inspectionMutation = useMutation({
    mutationFn: (input: {
      id: string;
      result: string;
      notes?: string;
      rejections?: { lineId: string; rejectedQuantityKg?: number; rejectedQuantityMeter?: number }[];
    }) => RawMessagesApi.recordInspection(input.id, { result: input.result, notes: input.notes, rejections: input.rejections }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ["raw-messages"] });
      qc.invalidateQueries({ queryKey: ["stock-traceability"] });
      setInspectionFor(null);
      setInspectionError(null);
    },
    onError: (err: ApiErrorLike) => setInspectionError(err?.response?.data?.title ?? t("common.error"))
  });

  const cancelMutation = useMutation({
    mutationFn: (input: { id: string; reason: string }) => RawMessagesApi.cancel(input.id, input.reason),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ["raw-messages"] });
      qc.invalidateQueries({ queryKey: ["stock-traceability"] });
      setCancelFor(null);
      setCancelReason("");
      setCancelError(null);
    },
    onError: (err: ApiErrorLike) => setCancelError(err?.response?.data?.title ?? t("common.error"))
  });

  const openCancel = (message: RawMessage) => {
    if (cancelFor === message.id) {
      setCancelFor(null);
      return;
    }
    setCancelFor(message.id);
    setCancelReason("");
    setCancelError(null);
  };

  const openInspection = (message: RawMessage) => {
    if (inspectionFor === message.id) {
      setInspectionFor(null);
      return;
    }
    setInspectionFor(message.id);
    setInspectionResult("AcceptedWithNotes");
    setInspectionNotes("");
    setInspectionError(null);
    setRejections(
      Object.fromEntries(message.lines.map((l) => [l.id, { kg: "", meter: "" } satisfies RejectionDraft]))
    );
  };

  const submitInspection = (message: RawMessage) => {
    const payload = message.lines
      .map((l) => {
        const draft = rejections[l.id] ?? { kg: "", meter: "" };
        return { lineId: l.id, rejectedQuantityKg: num(draft.kg), rejectedQuantityMeter: num(draft.meter) };
      })
      .filter((r) => (r.rejectedQuantityKg ?? 0) > 0 || (r.rejectedQuantityMeter ?? 0) > 0);

    if (payload.length === 0) {
      setInspectionError(t("raw.inspection.noReject"));
      return;
    }

    inspectionMutation.mutate({
      id: message.id,
      result: inspectionResult,
      notes: inspectionNotes || undefined,
      rejections: payload
    });
  };

  const updateLine = (idx: number, patch: Partial<LineDraft>) =>
    setLines((prev) => prev.map((l, i) => (i === idx ? { ...l, ...patch } : l)));

  const setRejection = (lineId: string, patch: Partial<RejectionDraft>) =>
    setRejections((prev) => ({ ...prev, [lineId]: { ...(prev[lineId] ?? { kg: "", meter: "" }), ...patch } }));

  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    createMutation.mutate({
      receiptDate,
      customerId,
      warehouseId,
      notes: notes || undefined,
      lines: lines
        .filter((l) => l.itemId && (l.quantityKg || l.quantityMeter))
        .map((l) => ({
          itemId: l.itemId,
          quantityKg: l.quantityKg ? Number(l.quantityKg) : undefined,
          quantityMeter: l.quantityMeter ? Number(l.quantityMeter) : undefined,
          pieceCount: l.pieceCount ? Number(l.pieceCount) : undefined,
          color: l.color.trim() || undefined,
          notes: l.notes || undefined
        })),
      requestId: requestId.current
    });
  };

  return (
    <>
      <PageHeader
        title={t("raw.title")}
        subtitle={t("raw.subtitle")}
        action={
          <div className="flex items-center gap-2">
            <ExportButtons
              excel={{ label: t("common.export"), action: RawMessagesExports.excel }}
              pdf={{ label: t("common.exportPdf"), action: RawMessagesExports.pdf }}
            />
            <Button onClick={() => setShowForm((s) => !s)}>{showForm ? t("common.cancel") : t("raw.new")}</Button>
          </div>
        }
      />

      {showForm && (
        <Card className="card-pad mb-6">
          <form onSubmit={submit} className="space-y-4">
            <div className="grid grid-cols-1 sm:grid-cols-3 gap-4">
              <div>
                <label className="field-label">{t("common.customer")}</label>
                <Select value={customerId} onChange={(e) => setCustomerId(e.target.value)} required>
                  <option value="">{t("common.selectCustomer")}</option>
                  {customers?.map((c) => (
                    <option key={c.id} value={c.id}>{c.code} - {c.name}</option>
                  ))}
                </Select>
              </div>
              <div>
                <label className="field-label">{t("common.warehouse")}</label>
                <Select value={warehouseId} onChange={(e) => setWarehouseId(e.target.value)} required>
                  <option value="">{t("common.selectWarehouse")}</option>
                  {warehouses?.map((w) => (
                    <option key={w.id} value={w.id}>{w.code} - {w.name}</option>
                  ))}
                </Select>
              </div>
              <div>
                <label className="field-label">{t("raw.receiptDate")}</label>
                <Input type="date" value={receiptDate} onChange={(e) => setReceiptDate(e.target.value)} required />
              </div>
            </div>

            <div>
              <div className="flex items-center justify-between mb-2">
                <label className="field-label">{t("raw.lines")}</label>
                <Button type="button" variant="ghost" onClick={() => setLines((p) => [...p, emptyLine()])}>{t("raw.addLine")}</Button>
              </div>
              <div className="space-y-3">
                {lines.map((line, idx) => (
                  <div key={idx} className="grid grid-cols-1 sm:grid-cols-7 gap-3 items-end bg-surface-sunken rounded-lg p-3">
                    <div className="sm:col-span-2">
                      <label className="field-label">{t("common.item")}</label>
                      <Select value={line.itemId} onChange={(e) => updateLine(idx, { itemId: e.target.value })} required>
                        <option value="">{t("common.select")}</option>
                        {items?.map((i) => (
                          <option key={i.id} value={i.id}>
                            {i.code} - {pick(i.nameAr, i.nameEn, i.name)} ({i.baseUnit})
                          </option>
                        ))}
                      </Select>
                    </div>
                    <div>
                      <label className="field-label">{t("raw.qtyKg")}</label>
                      <Input type="number" step="0.001" min="0" value={line.quantityKg}
                        onChange={(e) => updateLine(idx, { quantityKg: e.target.value })} />
                    </div>
                    <div>
                      <label className="field-label">{t("raw.qtyMeter")}</label>
                      <Input type="number" step="0.001" min="0" value={line.quantityMeter}
                        onChange={(e) => updateLine(idx, { quantityMeter: e.target.value })} />
                    </div>
                    <div>
                      <label className="field-label">{t("raw.piecesHint")}</label>
                      <Input type="number" min="0" value={line.pieceCount}
                        onChange={(e) => updateLine(idx, { pieceCount: e.target.value })} />
                    </div>
                    <div>
                      <label className="field-label">{t("raw.color")}</label>
                      <Input maxLength={100} value={line.color}
                        placeholder={t("raw.colorOptional")}
                        onChange={(e) => updateLine(idx, { color: e.target.value })} />
                    </div>
                    <div className="flex gap-2">
                      <Input placeholder={t("common.notes")} value={line.notes} onChange={(e) => updateLine(idx, { notes: e.target.value })} />
                      {lines.length > 1 && (
                        <Button type="button" variant="secondary" onClick={() => setLines((p) => p.filter((_, i) => i !== idx))}>
                          {t("common.remove")}
                        </Button>
                      )}
                    </div>
                  </div>
                ))}
              </div>
            </div>

            <div>
              <label className="field-label">{t("raw.generalNotes")}</label>
              <Input value={notes} onChange={(e) => setNotes(e.target.value)} />
            </div>

            <Button type="submit" disabled={createMutation.isPending}>
              {createMutation.isPending ? t("common.saving") : t("raw.saveMessage")}
            </Button>
            {error && <p className="form-error">{error}</p>}
          </form>
        </Card>
      )}

      <div className="mb-4 flex flex-wrap items-center justify-between gap-3">
        <SearchInput
          value={search}
          onChange={(e) => setSearch(e.target.value)}
          placeholder={t("common.searchPlaceholder")}
          aria-label={t("common.search")}
          className="w-full sm:w-80"
        />
        <Badge tone="gray">{visibleMessages.length}</Badge>
      </div>

      <div className="grid grid-cols-1 items-start gap-4 xl:grid-cols-[minmax(0,1fr)_300px]">
        <div className="space-y-4">
          {isLoading && <Card className="card-pad text-center text-ink-subtle">{t("common.loading")}</Card>}
          {!isLoading && visibleMessages.length === 0 && <Card className="card-pad text-center text-ink-subtle">{t("raw.empty")}</Card>}

          {visibleMessages.map((m) => (
            <div key={m.id} id={`message-${m.id}`}>
              <Card className="p-5">
            <div className="flex flex-wrap items-center justify-between gap-3 mb-3">
              <div>
                <span className="font-bold text-lg ltr-nums">{m.messageNumber}</span>
                <span className="text-ink-subtle mx-2">·</span>
                <span className="text-sm text-ink-muted">{m.customerCode} - {m.customerName}</span>
                <span className="text-ink-subtle mx-2">·</span>
                <span className="text-sm text-ink-muted">{m.warehouseName}</span>
                <span className="text-ink-subtle mx-2">·</span>
                <span className="text-sm text-ink-muted ltr-nums">{new Date(m.receiptDate).toLocaleDateString("en-GB")}</span>
              </div>
              <div className="flex flex-wrap items-center gap-2">
                <Link to={`/print/raw-message/${m.id}`} target="_blank">
                  <Button type="button" variant="ghost">{t("raw.previewPrint")}</Button>
                </Link>
                <Button variant="ghost" onClick={RawMessagesExports.documentPdf(m.id)}>{t("raw.downloadPdf")}</Button>
                <Badge tone={inspectionTone[m.inspectionStatus]}>{t(inspectionKey[m.inspectionStatus], m.inspectionStatus)}</Badge>
                {m.status === "Cancelled" ? (
                  <Badge tone="red">{t("raw.statusCancelled")}</Badge>
                ) : (
                  <>
                    <Button variant="secondary" onClick={() => inspectionMutation.mutate({ id: m.id, result: "Accepted" })}>
                      {t("raw.inspection.accept")}
                    </Button>
                    <Button variant="secondary" onClick={() => openInspection(m)}>
                      {t("raw.inspection.partial")}
                    </Button>
                    <Button variant="ghost" onClick={() => openCancel(m)}>{t("raw.cancel")}</Button>
                  </>
                )}
              </div>
            </div>

            <table className="table">
              <thead>
                <tr>
                  <th>{t("common.item")}</th>
                  <th>{t("raw.color")}</th>
                  <th>{t("raw.receivedQty")}</th>
                  <th>{t("raw.rejectedQty")}</th>
                  <th>{t("raw.acceptedQty")}</th>
                  <th>{t("raw.remainingQty")}</th>
                  <th>{t("raw.pieces")}</th>
                </tr>
              </thead>
              <tbody>
                {m.lines.map((l) => (
                  <tr key={l.id} className="border-b border-line last:border-0">
                    <td>{l.itemCode} - {l.itemName}</td>
                    <td dir="auto">{l.color ?? "-"}</td>
                    <td className="ltr-nums">
                      {l.quantityKg != null && `${l.quantityKg} ${t("common.kg")}`}
                      {l.quantityKg != null && l.quantityMeter != null && " / "}
                      {l.quantityMeter != null && `${l.quantityMeter} ${t("common.meter")}`}
                    </td>
                    <td className="ltr-nums text-danger-ink">
                      {l.rejectedQuantityKg == null && l.rejectedQuantityMeter == null
                        ? "-"
                        : [
                            l.rejectedQuantityKg != null ? `${l.rejectedQuantityKg} ${t("common.kg")}` : null,
                            l.rejectedQuantityMeter != null ? `${l.rejectedQuantityMeter} ${t("common.meter")}` : null
                          ].filter(Boolean).join(" / ")}
                    </td>
                    <td className="ltr-nums">
                      {l.acceptedQuantityKg != null && `${l.acceptedQuantityKg} ${t("common.kg")}`}
                      {l.acceptedQuantityKg != null && l.acceptedQuantityMeter != null && " / "}
                      {l.acceptedQuantityMeter != null && `${l.acceptedQuantityMeter} ${t("common.meter")}`}
                    </td>
                    <td className="ltr-nums font-medium">
                      {l.remainingKg != null && `${l.remainingKg} ${t("common.kg")}`}
                      {l.remainingKg != null && l.remainingMeter != null && " / "}
                      {l.remainingMeter != null && `${l.remainingMeter} ${t("common.meter")}`}
                    </td>
                    <td className="ltr-nums">{l.pieceCount ?? "-"}</td>
                  </tr>
                ))}
              </tbody>
            </table>

            {m.status === "Cancelled" && m.cancellationReason && (
              <div className="mt-3 rounded-lg border border-danger/30 bg-danger-soft/50 px-4 py-3 text-sm text-danger-ink">
                <div className="font-semibold">{t("raw.cancel.title")}</div>
                <div className="ltr-nums text-xs text-danger-ink">
                  {m.cancelledBy} · {m.cancelledAtUtc ? new Date(m.cancelledAtUtc).toLocaleString("en-GB") : ""}
                </div>
                <div className="mt-1" dir="auto">{m.cancellationReason}</div>
              </div>
            )}

            {cancelFor === m.id && (
              <div className="mt-4 rounded-lg border border-danger/30 bg-danger-soft/60 p-4">
                <div className="flex flex-wrap items-center justify-between gap-2 mb-1">
                  <span className="text-sm font-semibold text-danger-ink">{t("raw.cancel.title")}</span>
                  <span className="text-xs text-danger-ink">{t("raw.cancel.hint")}</span>
                </div>

                <div className="mt-3">
                  <label className="field-label">{t("raw.cancel.reason")}</label>
                  <Input
                    value={cancelReason}
                    maxLength={1000}
                    onChange={(e) => setCancelReason(e.target.value)}
                    placeholder={t("raw.cancel.reason")}
                  />
                </div>

                <div className="flex items-center gap-2 mt-3">
                  <Button
                    variant="danger"
                    disabled={!cancelReason.trim() || cancelMutation.isPending}
                    onClick={() => cancelMutation.mutate({ id: m.id, reason: cancelReason.trim() })}
                  >
                    {cancelMutation.isPending ? t("common.saving") : t("raw.cancel.submit")}
                  </Button>
                  <Button variant="ghost" onClick={() => setCancelFor(null)}>{t("common.cancel")}</Button>
                  {cancelError && <span className="form-error">{cancelError}</span>}
                </div>
              </div>
            )}

            {inspectionFor === m.id && (
              <div className="mt-4 rounded-lg border border-warning/30 bg-warning-soft/60 p-4">
                <div className="flex flex-wrap items-center justify-between gap-2 mb-1">
                  <span className="text-sm font-semibold text-warning-ink">{t("raw.inspection.title")}</span>
                  <span className="text-xs text-warning-ink">{t("raw.inspection.hint")}</span>
                </div>

                <div className="grid grid-cols-1 sm:grid-cols-2 gap-3 mt-3">
                  <div>
                    <label className="field-label">{t("raw.inspection.result")}</label>
                    <Select value={inspectionResult} onChange={(e) => setInspectionResult(e.target.value as "AcceptedWithNotes" | "Rejected")}>
                      <option value="AcceptedWithNotes">{t("raw.inspection.acceptedWithNotes")}</option>
                      <option value="Rejected">{t("raw.inspection.rejected")}</option>
                    </Select>
                  </div>
                  <div>
                    <label className="field-label">{t("raw.inspection.notes")}</label>
                    <Input value={inspectionNotes} onChange={(e) => setInspectionNotes(e.target.value)} />
                  </div>
                </div>

                <div className="mt-3 space-y-2">
                  {m.lines.map((l) => (
                    <div key={l.id} className="grid grid-cols-1 items-end gap-3 rounded-xl bg-surface/70 p-3 sm:grid-cols-3">
                      <div className="text-sm text-ink">
                        {l.itemCode} - {l.itemName}
                        <div className="text-2xs text-ink-subtle ltr-nums">
                          {t("raw.receivedQty")}: {l.quantityKg ?? "-"} {t("common.kg")} / {l.quantityMeter ?? "-"} {t("common.meter")}
                        </div>
                      </div>
                      <div>
                        <label className="field-label">{t("raw.rejectedQty")} ({t("common.kg")})</label>
                        <Input type="number" step="0.001" min="0" value={rejections[l.id]?.kg ?? ""}
                          onChange={(e) => setRejection(l.id, { kg: e.target.value })} />
                      </div>
                      <div>
                        <label className="field-label">{t("raw.rejectedQty")} ({t("common.meter")})</label>
                        <Input type="number" step="0.001" min="0" value={rejections[l.id]?.meter ?? ""}
                          onChange={(e) => setRejection(l.id, { meter: e.target.value })} />
                      </div>
                    </div>
                  ))}
                </div>

                <div className="flex items-center gap-2 mt-3">
                  <Button variant="secondary" disabled={inspectionMutation.isPending} onClick={() => submitInspection(m)}>
                    {inspectionMutation.isPending ? t("common.saving") : t("raw.inspection.save")}
                  </Button>
                  <Button variant="ghost" onClick={() => setInspectionFor(null)}>{t("common.cancel")}</Button>
                  {inspectionError && <span className="form-error">{inspectionError}</span>}
                </div>
              </div>
            )}
              </Card>
            </div>
          ))}
        </div>

        <aside className="sticky top-20 hidden xl:block">
          <Card className="card-pad">
            <div className="mb-3 flex items-center justify-between gap-2">
              <h2 className="card-title">{t("raw.recentMessages")}</h2>
              <Badge tone="gray">{Math.min(visibleMessages.length, 8)}</Badge>
            </div>
            <div className="space-y-2">
              {visibleMessages.slice(0, 8).map((message) => (
                <a
                  key={message.id}
                  href={`#message-${message.id}`}
                  className="block rounded-xl border border-line p-3 transition-colors hover:border-brand-300 hover:bg-brand-50"
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="font-semibold text-sm ltr-nums">{message.messageNumber}</span>
                    <span className="text-2xs text-ink-subtle ltr-nums">
                      {new Date(message.receiptDate).toLocaleDateString("en-GB")}
                    </span>
                  </div>
                  <div className="mt-1 truncate text-xs text-ink-muted">{message.customerName}</div>
                  <div className="mt-2 flex items-center justify-between gap-2">
                    <span className="text-2xs text-ink-subtle">{message.lines.length} {t("raw.lines")}</span>
                    <Badge tone={message.status === "Cancelled" ? "red" : "gray"}>{message.status}</Badge>
                  </div>
                </a>
              ))}
            </div>
          </Card>
        </aside>
      </div>
    </>
  );
}
