import { useState } from "react";
import { useParams, Link } from "react-router-dom";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ProductionOrdersApi, RawMessagesApi, ProductionStagesApi, MachinesApi, ProductionShiftsApi, type ProductionOrder, type ProductionPriority, type JobOrderType } from "@/api/client";

import { ProductionOrdersExports } from "@/api/exports";
import { PageHeader, Card, Button, Input, Select, Field, Badge, errorMessage } from "@/components/ui";
import StageRow from "@/pages/StageRow";
import AttachmentsPanel from "@/components/AttachmentsPanel";
import { useI18n } from "@/i18n";

const statusLabel: Record<string, string> = {
  // Paused = موقوف مؤقتًا: the order is resumable, which is what separates it
  // from a cancelled one (spec section 19).
  Draft: "مسودة", RawAllocated: "تم تخصيص الخام", InProduction: "قيد التشغيل", Paused: "موقوف مؤقتًا", Completed: "مكتمل", Cancelled: "ملغي"
};

export default function ProductionOrderDetailPage() {
  const { t } = useI18n();
  const { id } = useParams<{ id: string }>();
  const qc = useQueryClient();

  const { data: order, isLoading } = useQuery({
    queryKey: ["production-orders", id],
    queryFn: () => ProductionOrdersApi.get(id!),
    enabled: !!id
  });

  // The raw-allocation form (and the approval request it raised) is GONE: raw material is no longer
  // allocated to an existing Job Order. The deduction is made once, by the raw issue that CREATES the
  // order, which also records the order's single allocation row - see the read-only "الخام المصروف" card.
  const [cancelOpen, setCancelOpen] = useState(false);
  const [cancelReason, setCancelReason] = useState("");
  const [cancelError, setCancelError] = useState<string | null>(null);
  const [editOpen, setEditOpen] = useState(false);
  const [editError, setEditError] = useState<string | null>(null);
  const [editValues, setEditValues] = useState({
    orderDate: "", color: "", rawOrigin: "", customerReference: "", notes: "",
    priority: "Normal" as ProductionPriority, jobOrderType: "ClosedLine" as JobOrderType
  });

  const invalidate = () => {
    qc.invalidateQueries({ queryKey: ["production-orders", id] });
    qc.invalidateQueries({ queryKey: ["stock-traceability"] });
    qc.invalidateQueries({ queryKey: ["production-floor"] });
    qc.invalidateQueries({ queryKey: ["separates"] });
  };

  const editMutation = useMutation({
    mutationFn: (order: ProductionOrder) =>
      ProductionOrdersApi.update(order.id, {
        orderDate: editValues.orderDate,
        color: editValues.color || undefined,
        rawOrigin: editValues.rawOrigin || undefined,
        customerReference: editValues.customerReference || undefined,
        notes: editValues.notes || undefined,
        priority: editValues.priority,
        jobOrderType: editValues.jobOrderType
      }),
    onSuccess: () => { invalidate(); setEditOpen(false); setEditError(null); },
    onError: (err: ApiErrorLike) => setEditError(errorMessage(err, t("common.error")))
  });

  const cancelMutation = useMutation({
    mutationFn: () => ProductionOrdersApi.cancel(id!, cancelReason.trim()),
    onSuccess: () => { invalidate(); setCancelOpen(false); setCancelReason(""); setCancelError(null); },
    onError: (err: ApiErrorLike) => setCancelError(errorMessage(err, t("common.error")))
  });

  if (isLoading || !order) return <Card className="card-pad text-center text-ink-subtle">جارٍ التحميل...</Card>;

  // The ordinary cancellation ("unused raw material return") only covers cases A and B:
  // a draft with no issue, or an issued order that no stage has consumed yet. Once any stage
  // movement is recorded, the BACKEND refuses it (spec section 9, case C) - so the UI must not
  // offer the action that would fail; it explains the situation instead.
  const productionStarted = order.hasProductionStarted;
  const canCancel = !productionStarted && order.status !== "Completed" && order.status !== "Cancelled";
  const cancelBlockedByProduction = productionStarted && order.status !== "Cancelled";
  // Descriptive/scheduling edits are allowed while the order is open; the identity (customer/item),
  // the requested quantity, posted ledger rows and recorded stage output never change here.
  const canEdit = order.status !== "Completed" && order.status !== "Cancelled";
  const openEdit = () => {
    setEditValues({
      orderDate: order.orderDate.slice(0, 10),
      color: order.color ?? "",
      rawOrigin: order.rawOrigin ?? "",
      customerReference: order.customerReference ?? "",
      notes: order.notes ?? "",
      priority: order.priority,
      jobOrderType: order.jobOrderType
    });
    setEditError(null);
    setEditOpen(true);
  };
  return (
    <>
      <PageHeader
        title={order.orderNumber}
        subtitle={`${order.customerCode} - ${order.customerName} · ${order.itemCode} - ${order.itemName}${order.color ? " · " + order.color : ""}`}
        action={
          <div className="flex items-center gap-2">
            <Link to={`/print/production-order/${order.id}`} target="_blank"><Button type="button" variant="ghost">معاينة قبل الطباعة</Button></Link>
            <Button variant="ghost" onClick={ProductionOrdersExports.documentPdf(order.id)}>تنزيل PDF</Button>
            <Badge tone="blue">{statusLabel[order.status]}</Badge>
          </div>
        }
      />

      {canCancel && (
        <Card className="card-pad mb-6">
          {!cancelOpen ? (
            <div className="flex flex-wrap items-center justify-between gap-2">
              <p className="text-2xs text-ink-subtle">{t("po.cancelHint")}</p>
              <Button variant="ghost" size="sm" onClick={() => setCancelOpen(true)}>{t("po.cancelOrder")}</Button>
            </div>
          ) : (
            <div className="space-y-2">
              <p className="text-2xs text-ink-subtle">{t("po.cancelHint")}</p>
              <Field label={t("po.cancelReason")}>
                <Input value={cancelReason} onChange={(e) => setCancelReason(e.target.value)} />
              </Field>
              {cancelError && <p className="form-error">{cancelError}</p>}
              <div className="flex gap-2">
                <Button
                  disabled={cancelReason.trim() === "" || cancelMutation.isPending}
                  onClick={() => cancelMutation.mutate()}
                >
                  {t("po.confirmCancel")}
                </Button>
                <Button variant="secondary" onClick={() => { setCancelOpen(false); setCancelReason(""); setCancelError(null); }}>
                  {t("common.close")}
                </Button>
              </div>
            </div>
          )}
        </Card>
      )}

      {cancelBlockedByProduction && (
        <Card className="card-pad mb-6">
          <p className="text-2xs text-ink-subtle">{t("po.cancelBlockedStarted")}</p>
        </Card>
      )}

      {canEdit && (
        <Card className="card-pad mb-6">
          {!editOpen ? (
            <div className="flex flex-wrap items-center justify-between gap-2">
              <p className="text-2xs text-ink-subtle">{t("po.editHint")}</p>
              <Button variant="ghost" size="sm" onClick={openEdit}>{t("po.editDetails")}</Button>
            </div>
          ) : (
            <div className="space-y-3">
              <p className="text-2xs text-ink-subtle">{t("po.editHint")}</p>
              <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-3 gap-3">
                <Field label={t("po.orderDate")}>
                  <Input type="date" value={editValues.orderDate} onChange={(e) => setEditValues({ ...editValues, orderDate: e.target.value })} />
                </Field>
                <Field label={t("po.color")}>
                  <Input value={editValues.color} onChange={(e) => setEditValues({ ...editValues, color: e.target.value })} />
                </Field>
                <Field label={t("po.customerReference")}>
                  <Input value={editValues.customerReference} onChange={(e) => setEditValues({ ...editValues, customerReference: e.target.value })} />
                </Field>
                <Field label={t("po.rawOrigin")}>
                  <Input value={editValues.rawOrigin} onChange={(e) => setEditValues({ ...editValues, rawOrigin: e.target.value })} />
                </Field>
                <Field label={t("po.priority")}>
                  <Select value={editValues.priority} onChange={(e) => setEditValues({ ...editValues, priority: e.target.value as ProductionPriority })}>
                    <option value="Low">Low</option>
                    <option value="Normal">Normal</option>
                    <option value="High">High</option>
                    <option value="Urgent">Urgent</option>
                  </Select>
                </Field>
                <Field label={t("po.lineType")}>
                  <Select value={editValues.jobOrderType} onChange={(e) => setEditValues({ ...editValues, jobOrderType: e.target.value as JobOrderType })}>
                    <option value="ClosedLine">{t("jo.type.ClosedLine")}</option>
                    <option value="OpenLine">{t("jo.type.OpenLine")}</option>
                  </Select>
                </Field>
                <Field label={t("common.notes")}>
                  <Input value={editValues.notes} onChange={(e) => setEditValues({ ...editValues, notes: e.target.value })} />
                </Field>
              </div>
              <p className="text-2xs text-warning-ink">{t("po.editRestricted")}</p>
              {editError && <p className="form-error">{editError}</p>}
              <div className="flex gap-2">
                <Button disabled={editMutation.isPending || editValues.orderDate === ""} onClick={() => order && editMutation.mutate(order)}>
                  {t("common.save")}
                </Button>
                <Button variant="secondary" onClick={() => { setEditOpen(false); setEditError(null); }}>{t("common.close")}</Button>
              </div>
            </div>
          )}
        </Card>
      )}

      {/* Raw material ledger for THIS order - READ ONLY. Material is issued ONCE, by the raw issue that
          created the order (POST /production-orders/issue); that issue posts the OUT movement and records the
          order's single allocation row in the same transaction. There is deliberately no allocation form
          here any more: a reserved quantity that deducted nothing was a second, conflicting way to claim
          raw material, and it is what allowed the same lot to be deducted twice. Pausing releases material
          and resuming issues it again, each through its own real ledger movement. */}
      <Card className="card-pad mb-6">
        <h2 className="card-title mb-1">{t("po.rawIssue", "الخام المصروف")}</h2>
        <p className="text-xs text-ink-muted mb-4">{t("po.rawIssueHint")}</p>

        <div className="grid grid-cols-2 sm:grid-cols-4 gap-3 mb-4">
          <div className="rounded-lg bg-surface-sunken px-3 py-2">
            <div className="text-2xs text-ink-muted">{t("po.alloc.required")}</div>
            <div className="ltr-nums font-medium">
              {order.requestedQuantityKg != null && `${order.requestedQuantityKg} ${t("common.kg")} `}
              {order.requestedQuantityMeter != null && `${order.requestedQuantityMeter} ${t("common.meter")}`}
            </div>
          </div>
          <div className="rounded-lg bg-surface-sunken px-3 py-2">
            <div className="text-2xs text-ink-muted">{t("po.alloc.allocated")}</div>
            <div className="ltr-nums font-medium">
              {(order.requestedQuantityKg != null || order.allocatedQuantityKg > 0) &&
                `${order.allocatedQuantityKg} ${t("common.kg")} `}
              {(order.requestedQuantityMeter != null || order.allocatedQuantityMeter > 0) &&
                `${order.allocatedQuantityMeter} ${t("common.meter")}`}
            </div>
          </div>
          <div className="rounded-lg bg-surface-sunken px-3 py-2">
            <div className="text-2xs text-ink-muted">{t("po.alloc.remaining")}</div>
            <div className="ltr-nums font-medium">
              {(order.requestedQuantityKg != null || order.allocatedQuantityKg > 0) &&
                `${order.remainingToAllocateKg} ${t("common.kg")} `}
              {(order.requestedQuantityMeter != null || order.allocatedQuantityMeter > 0) &&
                `${order.remainingToAllocateMeter} ${t("common.meter")}`}
            </div>
          </div>
          <div className={`rounded-xl px-3 py-2 ${order.isRawAllocationComplete ? "bg-success-soft" : "bg-warning-soft"}`}>
            <div className="text-2xs text-ink-muted">{t("po.alloc.status")}</div>
            <div className={order.isRawAllocationComplete ? "text-sm font-medium text-success-ink" : "text-sm font-medium text-warning-ink"}>
              {order.isRawAllocationComplete ? t("po.alloc.statusComplete") : t("po.alloc.statusIncomplete")}
            </div>
          </div>
        </div>

        {order.rawAllocations.length > 0 ? (
          <table className="table">
            <thead>
              <tr>
                <th>{t("po.rawIssueLot")}</th>
                <th>{t("po.rawIssueQuantity")}</th>
                <th>{t("po.rawIssueDate", "التاريخ")}</th>
                <th>{t("po.rawIssueBy")}</th>
              </tr>
            </thead>
            <tbody>
              {order.rawAllocations.map((a) => (
                <tr key={a.id} className="border-b border-line last:border-0">
                  <td className="ltr-nums font-medium">{a.messageNumber}</td>
                  <td className="ltr-nums">
                    {a.quantityKg != null && `${a.quantityKg} كجم`}
                    {a.quantityKg != null && a.quantityMeter != null && " / "}
                    {a.quantityMeter != null && `${a.quantityMeter} م`}
                  </td>
                  <td className="ltr-nums text-ink-muted">
                    {a.allocatedAtUtc ? new Date(a.allocatedAtUtc).toLocaleDateString("en-GB") : "—"}
                  </td>
                  <td className="text-ink-muted">{a.allocatedBy}</td>
                </tr>
              ))}
            </tbody>
          </table>
        ) : (
          <p className="text-sm text-ink-subtle">{t("po.rawIssueNone")}</p>
        )}

        <p className="mt-3 text-2xs text-ink-subtle">{t("po.rawIssueFootnote")}</p>
      </Card>

      {/* Stage timeline */}
      <Card className="card-pad">
        <h2 className="card-title mb-1">مراحل التشغيل</h2>
        <p className="mb-4 text-2xs text-ink-subtle">{t("stage.transferHint")}</p>
        <div className="space-y-3">
          {order.stageExecutions.map((s) => (
            <StageRow key={s.id} stage={s} />
          ))}
        </div>
      </Card>

      {/* Stage transfer (spec sections 13-17) and Pause/Resume (spec section 19). */}
      <StageFlowPanel order={order} />
      {order.stageExecutions.filter((s) => s.drawingNumber).map((s) => (
        <p key={`drawing-${s.id}`} className="mt-2 text-sm">{s.stageName} · {t("printing.drawingNumber")}: <b dir="auto">{s.drawingNumber}</b></p>
      ))}

      {/* Private attachments for this job order (spec section 47). */}
      <div className="mt-6">
        <AttachmentsPanel entityType="ProductionOrder" entityId={order.id} />
      </div>
    </>
  );
}

/**
 * The dynamic stage flow and the pause/resume controls (spec sections 13-17 and 19).
 *
 * There is no "End Stage" button here: the single transfer form IS the end of a
 * stage. It closes the current stage with the output the user types, which locks
 * it, and activates exactly the stage they picked next, baselined on that output.
 * Picking the stage marked الجاهز moves the output into Ready Goods and completes
 * the order, which is why there is no separate "End Job Order" button either.
 */
function StageFlowPanel({ order }: { order: ProductionOrder }) {
  const { t } = useI18n();
  const qc = useQueryClient();

  // Off by default: ticking an operation MOVES the job there and records nothing. Switching this on says
  // "and record what this operation consumed and produced" as well.
  const [recordFigures, setRecordFigures] = useState(false);
  const [drawingNumber, setDrawingNumber] = useState("");
  const [machineId, setMachineId] = useState("");
  const [productionShiftId, setProductionShiftId] = useState("");
  const [drawingReason, setDrawingReason] = useState("");
  const [inputKg, setInputKg] = useState("");
  const [inputMeter, setInputMeter] = useState("");
  const [outputKg, setOutputKg] = useState("");
  const [outputMeter, setOutputMeter] = useState("");
  const [separatesKg, setSeparatesKg] = useState("");
  const [separatesMeter, setSeparatesMeter] = useState("");
  const [secondGradeKg, setSecondGradeKg] = useState("");
  const [secondGradeMeter, setSecondGradeMeter] = useState("");
  const [secondGradePieceCount, setSecondGradePieceCount] = useState("");
  const [notes, setNotes] = useState("");
  const [flowError, setFlowError] = useState<string | null>(null);

  const [pauseOpen, setPauseOpen] = useState(false);
  const [releaseKg, setReleaseKg] = useState("");
  const [releaseMeter, setReleaseMeter] = useState("");
  const [pauseReason, setPauseReason] = useState("");
  const [releaseLotId, setReleaseLotId] = useState("");
  const [resumeQtyKg, setResumeQtyKg] = useState("");
  const [resumeQtyMeter, setResumeQtyMeter] = useState("");
  const [resumeMessageId, setResumeMessageId] = useState("");
  const [resumeItemId, setResumeItemId] = useState("");

  const current = order.stageExecutions.find((s) => s.status === "InProgress") ?? null;

  const { data: availableMachines } = useQuery({
    queryKey: ["machines", "for-stage", current?.stageDefinitionId],
    queryFn: () => MachinesApi.list({ activeOnly: true, stageDefinitionId: current!.stageDefinitionId }),
    enabled: !!current
  });
  const { data: activeShifts } = useQuery({
    queryKey: ["production-shifts", "active"],
    queryFn: () => ProductionShiftsApi.list({ activeOnly: true })
  });

  const { data: stages } = useQuery({
    queryKey: ["production-stages", "all"],
    queryFn: () => ProductionStagesApi.list()
  });
  const { data: messages } = useQuery({
    queryKey: ["raw-messages", "for-allocation", order.customerId],
    queryFn: () => RawMessagesApi.list({ customerId: order.customerId, onlyWithBalance: true }),
    enabled: resumeMessageId !== "" || order.status === "Paused"
  });

  const invalidate = () => {
    qc.invalidateQueries({ queryKey: ["production-orders", order.id] });
    qc.invalidateQueries({ queryKey: ["stock-traceability"] });
    qc.invalidateQueries({ queryKey: ["production-floor"] });
    qc.invalidateQueries({ queryKey: ["separates"] });
  };

  /**
   * Moves the job to the chosen operation - ticking its box IS the move.
   *
   * `recordFigures` is false for the ordinary case, which makes the transfer a ROUTE step: the operation is
   * closed with no output, no loss and no stock movement at all (the server refuses to invent production
   * from a selection). It is true only when the operator explicitly asked to record this operation's figures,
   * or when the chosen operation is the Ready Goods stop - whose final weights are exactly what posts the
   * ready-goods stock and are therefore mandatory. Every figure sent is validated server-side against the
   * item's own units and is never converted between KG and Meter.
   */
  const transferMutation = useMutation({
    mutationFn: (input: { nextStageDefinitionId: string; recordFigures: boolean; machineId?: string; productionShiftId?: string }) =>
      ProductionOrdersApi.transferStage(current!.id, {
        nextStageDefinitionId: input.nextStageDefinitionId,
        drawingNumber: drawingNumber.trim() || undefined,
        inputKg: input.recordFigures && inputKg ? Number(inputKg) : undefined,
        inputMeter: input.recordFigures && inputMeter ? Number(inputMeter) : undefined,
        outputKg: input.recordFigures && outputKg ? Number(outputKg) : undefined,
        outputMeter: input.recordFigures && outputMeter ? Number(outputMeter) : undefined,
        separatesKg: input.recordFigures && separatesKg ? Number(separatesKg) : undefined,
        separatesMeter: input.recordFigures && separatesMeter ? Number(separatesMeter) : undefined,
        secondGradeKg: input.recordFigures && secondGradeKg ? Number(secondGradeKg) : undefined,
        secondGradeMeter: input.recordFigures && secondGradeMeter ? Number(secondGradeMeter) : undefined,
        secondGradePieceCount: input.recordFigures && secondGradePieceCount ? Number(secondGradePieceCount) : undefined,
        machineId: input.machineId || undefined,
        productionShiftId: input.productionShiftId || undefined,
        notes: notes.trim() || undefined
      }),
    onSuccess: () => {
      invalidate();
      setRecordFigures(false);
      setDrawingNumber("");
      setMachineId("");
      setProductionShiftId("");
      setInputKg("");
      setInputMeter("");
      setOutputKg("");
      setOutputMeter("");
      setSeparatesKg("");
      setSeparatesMeter("");
      setSecondGradeKg("");
      setSecondGradeMeter("");
      setSecondGradePieceCount("");
      setNotes("");
      setFlowError(null);
    },
    onError: (err) => setFlowError(errorMessage(err, t("common.error")))
  });

  const pauseMutation = useMutation({
    mutationFn: () =>
      ProductionOrdersApi.pause(order.id, {
        releaseKg: releaseKg ? Number(releaseKg) : undefined,
        releaseMeter: releaseMeter ? Number(releaseMeter) : undefined,
        reason: pauseReason.trim(),
        // The lot is named only when material actually goes back: the release is read
        // from the ledger per lot, and with several source lots the backend refuses to
        // pick one on its own (no FIFO).
        rawMessageId: releaseKg || releaseMeter ? releaseLotId || null : null
      }),
    onSuccess: () => {
      invalidate();
      setPauseOpen(false);
      setReleaseKg("");
      setReleaseMeter("");
      setReleaseLotId("");
      setPauseReason("");
      setFlowError(null);
    },
    onError: (err) => setFlowError(errorMessage(err, t("common.error")))
  });

  const resumeMutation = useMutation({
    mutationFn: () =>
      ProductionOrdersApi.resume(order.id, {
        rawMessageId: resumeMessageId,
        itemId: resumeItemId,
        quantityKg: resumeQtyKg ? Number(resumeQtyKg) : undefined,
        quantityMeter: resumeQtyMeter ? Number(resumeQtyMeter) : undefined
      }),
    onSuccess: () => {
      invalidate();
      setResumeMessageId("");
      setResumeItemId("");
      setResumeQtyKg("");
      setResumeQtyMeter("");
      setFlowError(null);
    },
    onError: (err) => setFlowError(errorMessage(err, t("common.error")))
  });

  const isPaused = order.status === "Paused";
  // Pause is only offered while the job is genuinely running and has material
  // issued; a draft or finished order has nothing to release.
  const canPause = !isPaused && (order.status === "InProduction" || order.status === "RawAllocated");
  const drawingMutation = useMutation({
    mutationFn: () => ProductionOrdersApi.updateDrawing(current!.id, drawingNumber.trim(), drawingReason.trim()),
    onSuccess: () => { invalidate(); setDrawingNumber(""); setDrawingReason(""); setFlowError(null); },
    onError: (err) => setFlowError(errorMessage(err, t("common.error")))
  });
  // Correcting the drawing number of a run that has ALREADY CLOSED. The figure is documentary (the
  // delivery statement reads it live from the executions), so a typo stays correctable - but only with
  // a reason, which the backend requires and writes to the audit trail with the old value.
  const [drawingFixFor, setDrawingFixFor] = useState<string | null>(null);
  const [drawingFixValue, setDrawingFixValue] = useState("");
  const [drawingFixReason, setDrawingFixReason] = useState("");
  const drawingFixMutation = useMutation({
    mutationFn: (input: { id: string; drawingNumber: string; reason: string }) =>
      ProductionOrdersApi.updateDrawing(input.id, input.drawingNumber, input.reason),
    onSuccess: () => { invalidate(); setDrawingFixFor(null); setDrawingFixValue(""); setDrawingFixReason(""); setFlowError(null); },
    onError: (err) => setFlowError(errorMessage(err, t("common.error")))
  });
  // A printing operation may run MORE THAN ONCE on the same Job Order - one execution per drawing, each
  // with its own drawing number (spec sections 19-22). The operation currently in progress is therefore
  // offered again as "another print run" when it requires a drawing number; every other operation keeps the
  // original rule, so no repeat route is invented anywhere else. The list itself stays DYNAMIC: it is the
  // configured, active operations, minus the one already running (unless it may run again), minus formation.
  const currentStageOption = (stages ?? []).filter(
    (s) => s.isActive && current?.requiresDrawingNumber && s.id === current?.stageDefinitionId
  );
  const candidateStages = [
    ...(stages ?? []).filter((s) => s.isActive && s.id !== current?.stageDefinitionId && !s.isFormationStage),
    ...currentStageOption
  ];

  const stageById = (id: string) => candidateStages.find((s) => s.id === id);
  const nextRequiresDrawingFor = (id: string) => stageById(id)?.requiresDrawingNumber ?? false;
  const existingDrawingFor = (id: string) =>
    order.stageExecutions.find((s) => s.stageDefinitionId === id && s.drawingNumber)?.drawingNumber;

  // The Ready Goods stop is the one operation whose weights are mandatory: it is the LAST operation before
  // the warehouse, and the figures entered for it are what the ready-goods stock is posted from.
  const readyGoodsTarget = candidateStages.some((s) => s.isReadyGoodsStage);
  const num = (v: string) => (v.trim() === "" ? null : Number(v));
  const finalRawKg = num(inputKg);
  const finalRawMeter = num(inputMeter);
  const finalReadyKg = num(outputKg);
  const finalReadyMeter = num(outputMeter);
  const finalSeparatesKg = num(separatesKg);
  const finalSecondGradeKg = num(secondGradeKg);
  // Waste is weight only: original raw KG - first-grade ready KG - separates KG - second-grade KG.
  // Metres remain an independent length and are never converted into waste. Keep this preview aligned
  // with the delivery statement's server-side calculation.
  const wasteKg = finalRawKg != null && finalReadyKg != null
    ? finalRawKg - finalReadyKg - (finalSeparatesKg ?? 0) - (finalSecondGradeKg ?? 0)
    : null;
  const finalWasteKg = wasteKg != null && wasteKg >= 0 ? wasteKg : null;
  const finalWasteNegativeKg = wasteKg != null && wasteKg < 0;
  // The final capture is complete when the ready weight AND the original raw weight it is measured against
  // are both recorded - in the unit the operation is actually running in. Separates are deliberately absent.
  const finalCaptureComplete = (finalReadyKg != null || finalReadyMeter != null) && (finalRawKg != null || finalRawMeter != null);
  const isAnotherPrintRunHintShown = candidateStages.some((s) => s.id === current?.stageDefinitionId);

  /** Ticking an operation moves the job there at once - and records production only when asked to. */
  const tickStage = (stageDefinitionId: string) => {
    setFlowError(null);
    const isReady = stageById(stageDefinitionId)?.isReadyGoodsStage ?? false;

    if (isReady && !finalCaptureComplete) {
      setFlowError(t("stage.finalCaptureRequired"));
      return;
    }
    if (isReady && finalWasteNegativeKg) {
      setFlowError(t("stage.wasteNegative"));
      return;
    }
    if (!isReady && recordFigures && !outputKg && !outputMeter) {
      setFlowError(t("stage.outputRequiredForRecording"));
      return;
    }

    transferMutation.mutate({ nextStageDefinitionId: stageDefinitionId, recordFigures: isReady || recordFigures, machineId, productionShiftId });
  };

  const resumeLines = messages?.find((m) => m.id === resumeMessageId)?.lines ?? [];

  return (
    <Card className="card-pad mt-6">
      <div className="flex flex-wrap items-center justify-between gap-2 mb-1">
        <h2 className="card-title">{t("stage.transfer")}</h2>
        {canPause && !pauseOpen && (
          <Button variant="secondary" size="sm" onClick={() => setPauseOpen(true)}>
            {t("pause.title")}
          </Button>
        )}
      </div>
      <p className="mb-3 text-2xs text-ink-subtle">{t("stage.transferHint")}</p>

      {flowError && <p className="mb-3 text-sm text-danger-ink">{flowError}</p>}

      {isPaused ? (
        <div className="rounded-lg bg-warning-soft p-3">
          <p className="mb-2 text-sm font-medium">{t("resume.title")}</p>
          <p className="mb-3 text-2xs">{t("resume.hint")}</p>

          {order.previousCycleLossPercent != null && (
            <p className="mb-3 text-2xs">
              {t("resume.previousLoss")}: <span className="ltr-nums">{order.previousCycleLossPercent}%</span>
              {" · "}
              {t("resume.expected")}:{" "}
              <span className="ltr-nums">
                {order.expectedOutputKg != null ? `${order.expectedOutputKg} KG` : `${order.expectedOutputMeter ?? 0} Meter`}
              </span>
              {" — "}
              {t("resume.expectedHint")}
            </p>
          )}

          <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3 items-end">
            <Field label={t("common.customer", "العميل")}>
              <Select value={resumeMessageId} onChange={(e) => setResumeMessageId(e.target.value)}>
                <option value="">{t("prod.selectMessage", "اختر الرسالة")}</option>
                {(messages ?? []).map((m) => (
                  <option key={m.id} value={m.id}>{m.messageNumber}</option>
                ))}
              </Select>
            </Field>
            <Field label={t("common.item", "الصنف")}>
              <Select value={resumeItemId} onChange={(e) => setResumeItemId(e.target.value)} disabled={!resumeMessageId}>
                <option value="">{t("common.select", "اختر")}</option>
                {resumeLines.map((l) => (
                  <option key={l.id} value={l.itemId}>{l.itemCode}</option>
                ))}
              </Select>
            </Field>
            <Field label={t("resume.newQtyKg")}>
              <Input type="number" min={0} step="0.01" value={resumeQtyKg} onChange={(e) => setResumeQtyKg(e.target.value)} />
            </Field>
            <Field label={t("resume.newQtyMeter")}>
              <Input type="number" min={0} step="0.01" value={resumeQtyMeter} onChange={(e) => setResumeQtyMeter(e.target.value)} />
            </Field>
          </div>
          <div className="mt-3">
            <Button
              disabled={!resumeMessageId || !resumeItemId || (!resumeQtyKg && !resumeQtyMeter) || resumeMutation.isPending}
              onClick={() => resumeMutation.mutate()}
            >
              {t("resume.title")}
            </Button>
          </div>
        </div>
      ) : pauseOpen ? (
        <div className="rounded-lg bg-surface-sunken p-3">
          <p className="mb-3 text-2xs text-ink-subtle">{t("pause.hint")}</p>
          <p className="mb-3 text-2xs">{t("pause.bound")}</p>
          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3 items-end">
            <Field label={t("pause.releaseKg")}>
              <Input type="number" min={0} step="0.01" value={releaseKg} onChange={(e) => setReleaseKg(e.target.value)} />
            </Field>
            <Field label={t("pause.releaseMeter")}>
              <Input type="number" min={0} step="0.01" value={releaseMeter} onChange={(e) => setReleaseMeter(e.target.value)} />
            </Field>
          </div>
          {(releaseKg !== "" || releaseMeter !== "") && order.rawAllocations.length > 0 && (
            <Field label={t("pause.releaseLot")}>
              <Select value={releaseLotId} onChange={(e) => setReleaseLotId(e.target.value)}>
                <option value="">{t("common.select")}</option>
                {order.rawAllocations.map((a) => (
                  <option key={a.id} value={a.rawMessageId}>
                    {a.messageNumber}{a.quantityKg != null ? ` - ${a.quantityKg} كجم` : ""}{a.quantityMeter != null ? ` ${a.quantityMeter} م` : ""}
                  </option>
                ))}
              </Select>
            </Field>
          )}
          <Field label={t("pause.reason")}>
            <Input value={pauseReason} onChange={(e) => setPauseReason(e.target.value)} />
          </Field>
          <div className="mt-3 flex gap-2">
            <Button
              disabled={
                (!releaseKg && !releaseMeter) || pauseReason.trim() === "" || pauseMutation.isPending ||
                ((releaseKg !== "" || releaseMeter !== "") && order.rawAllocations.length > 1 && !releaseLotId)
              }
              onClick={() => pauseMutation.mutate()}
            >
              {t("pause.title")}
            </Button>
            <Button variant="secondary" onClick={() => setPauseOpen(false)}>{t("common.close")}</Button>
          </div>
        </div>
      ) : current ? (
        <div>
          <div className="mb-3 grid grid-cols-2 sm:grid-cols-4 gap-3 text-sm">
            <div>
              <div className="text-2xs text-ink-subtle">{t("stage.baseline")}</div>
              <div className="ltr-nums font-medium">
                {current.baselineKg != null ? `${current.baselineKg} KG` : `${current.baselineMeter ?? 0} Meter`}
              </div>
            </div>
            <div>
              <div className="text-2xs text-ink-subtle">{t("stage.lossPercent")}</div>
              <div className="ltr-nums font-medium">
                {current.lossPercentKg != null ? `${current.lossPercentKg}%` : "—"}
              </div>
            </div>
            <div>
              <div className="text-2xs text-ink-subtle">{t("stage.nextStage")}</div>
              <div className="font-medium">{current.stageName}</div>
            </div>
            <div>
              <div className="text-2xs text-ink-subtle">{t("common.status", "الحالة")}</div>
              <Badge tone="yellow">{t("prod.stage.inProgress", "جارية")}</Badge>
            </div>
          </div>

          {order.stageExecutions.filter((s) => s.drawingNumber).map((s) => (
            <div key={s.id} className="mb-2">
              <p className="text-sm">
                {s.stageName} · {t("printing.drawingNumber")}: <b dir="auto">{s.drawingNumber}</b>
                {s.requiresDrawingNumber && s.status === "Completed" && (
                  <button
                    type="button"
                    className="btn-link ms-2"
                    onClick={() => {
                      if (drawingFixFor === s.id) { setDrawingFixFor(null); return; }
                      setDrawingFixFor(s.id);
                      setDrawingFixValue(s.drawingNumber ?? "");
                      setDrawingFixReason("");
                    }}
                  >
                    {t("printing.correct")}
                  </button>
                )}
              </p>
              {drawingFixFor === s.id && (
                <div className="mt-2 grid grid-cols-1 gap-3 rounded-lg border border-warning/30 bg-warning-soft/60 p-3 sm:grid-cols-3">
                  <Field label={t("printing.drawingNumber")}>
                    <Input maxLength={100} value={drawingFixValue} onChange={(e) => setDrawingFixValue(e.target.value)} />
                  </Field>
                  <Field label={t("pause.reason")}>
                    <Input value={drawingFixReason} onChange={(e) => setDrawingFixReason(e.target.value)} />
                  </Field>
                  <div className="flex items-end gap-2">
                    <Button
                      size="sm"
                      disabled={!drawingFixValue.trim() || !drawingFixReason.trim() || drawingFixMutation.isPending}
                      onClick={() => drawingFixMutation.mutate({ id: s.id, drawingNumber: drawingFixValue.trim(), reason: drawingFixReason.trim() })}
                    >
                      {t("printing.correct")}
                    </Button>
                    <p className="kpi-footnote">{t("printing.closedRunHint")}</p>
                  </div>
                </div>
              )}
            </div>
          ))}
          {/* The drawing number a printing operation must name before it can be left - either because the
              operation being CLOSED requires one, or because the operation being moved to does. */}
          {(current.requiresDrawingNumber || candidateStages.some((s) => s.requiresDrawingNumber)) && (
            <div className="mb-3 grid grid-cols-1 sm:grid-cols-2 gap-3">
              <Field label={t("printing.drawingNumber")}>
                <Input maxLength={100} value={drawingNumber} onChange={(e) => setDrawingNumber(e.target.value)} placeholder={t("printing.required")} />
              </Field>
              {current.requiresDrawingNumber && <>
                <Field label={t("pause.reason")}><Input value={drawingReason} onChange={(e) => setDrawingReason(e.target.value)} /></Field>
                <Button disabled={!drawingNumber.trim() || !drawingReason.trim() || drawingMutation.isPending} onClick={() => drawingMutation.mutate()}>{t("printing.correct")}</Button>
              </>}
            </div>
          )}
          {/* The LAST operation before the Ready Goods warehouse records the final weights: the original
              raw it started from, the ready weight in KG and the final metres, with the separates optional.
              The waste is DERIVED from them - original raw - ready weight - separates - per unit, never
              converted between KG and Meter, and shown here before the move is made. */}
          {readyGoodsTarget && (
            <div className="mb-4 rounded-lg border border-success/30 bg-success-soft/40 p-3">
              <p className="mb-1 text-sm font-medium text-success-ink">{t("stage.finalCapture")}</p>
              <p className="mb-3 text-2xs text-ink-subtle">{t("stage.finalCaptureHint")}</p>
              <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3">
                <Field label={t("stage.originalRawKg")}>
                  <Input type="number" min={0} step="0.01" value={inputKg} onChange={(e) => setInputKg(e.target.value)} />
                </Field>
                <Field label={t("stage.readyWeightKg")}>
                  <Input type="number" min={0} step="0.01" value={outputKg} onChange={(e) => setOutputKg(e.target.value)} />
                </Field>
                <Field label={t("stage.finalMeter")}>
                  <Input type="number" min={0} step="0.01" value={outputMeter} onChange={(e) => setOutputMeter(e.target.value)} />
                </Field>
                {/* Separates and second grade are their own recorded streams, not first-grade output.
                    Waste preview below subtracts both without converting KG and Meter. */}
                <Field label={t("stage.separatesKgOptional")}>
                  <Input type="number" min={0} step="0.01" value={separatesKg} onChange={(e) => setSeparatesKg(e.target.value)} />
                </Field>
                <Field label={t("stage.separatesMeterOptional")}>
                  <Input type="number" min={0} step="0.01" value={separatesMeter} onChange={(e) => setSeparatesMeter(e.target.value)} />
                </Field>
                <Field label={t("stage.secondGradeKg")}>
                  <Input type="number" min={0} step="0.01" value={secondGradeKg} onChange={(e) => setSecondGradeKg(e.target.value)} />
                </Field>
                <Field label={t("stage.secondGradeMeter")}>
                  <Input type="number" min={0} step="0.01" value={secondGradeMeter} onChange={(e) => setSecondGradeMeter(e.target.value)} />
                </Field>
                <Field label={t("stage.secondGradePieceCount", "عدد أتواب الدرجة الثانية")}>
                  <Input type="number" min={0} step="1" value={secondGradePieceCount} onChange={(e) => setSecondGradePieceCount(e.target.value)} />
                </Field>
                <div className="rounded-lg bg-surface px-3 py-2">
                  <div className="text-2xs text-ink-muted">{t("stage.waste")}</div>
                  <div className="ltr-nums font-semibold">
                    {/* الوزن فقط: لا يوجد هالك بالمتر */}
                    {finalWasteKg != null ? `${finalWasteKg} ${t("common.kg")}` : "—"}
                  </div>
                </div>
              </div>
              {finalWasteNegativeKg && (
                <p className="mt-2 text-sm text-danger-ink">{t("stage.wasteNegative")}</p>
              )}
            </div>
          )}

          <div className="mb-3 grid grid-cols-1 gap-3 sm:grid-cols-2">
            <Field label={t("prodResources.currentStageMachine")}>
              <Select value={machineId} onChange={(event) => setMachineId(event.target.value)}>
                <option value="">{t("prodResources.notRecorded")}</option>
                {(availableMachines ?? []).map((machine) => (
                  <option key={machine.id} value={machine.id}>{machine.code} — {machine.name}</option>
                ))}
              </Select>
            </Field>
            <Field label={t("prodResources.currentStageShift")}>
              <Select value={productionShiftId} onChange={(event) => setProductionShiftId(event.target.value)}>
                <option value="">{t("prodResources.notRecorded")}</option>
                {(activeShifts ?? []).map((shift) => (
                  <option key={shift.id} value={shift.id}>{shift.code} — {shift.name}</option>
                ))}
              </Select>
            </Field>
          </div>

          {/* The operations the job can move to - ONE checkbox each, the dynamic stage list unchanged.
              Ticking one MOVES the order there immediately and saves the move: that IS the transfer, and
              there is no separate "end stage" step. By default the move records NO production and posts NO
              stock - a selection is a routing decision, not a weighing - and the server refuses to invent an
              output for it. The single exception is the Ready Goods stop, which demands the final weights
              above because that is what posts the ready-goods stock. */}
          <p className="mb-1 text-2xs text-ink-subtle">{t("stage.chooseNext")}</p>
          <div className="grid grid-cols-1 gap-2 sm:grid-cols-2">
            {candidateStages.map((s) => {
              const isReady = s.isReadyGoodsStage;
              const isCurrentAgain = s.id === current?.stageDefinitionId;
              const needsFinalCapture = isReady && !finalCaptureComplete;
              const blocked =
                transferMutation.isPending ||
                needsFinalCapture ||
                (nextRequiresDrawingFor(s.id) && isCurrentAgain && !drawingNumber.trim()) ||
                (nextRequiresDrawingFor(s.id) && !isCurrentAgain && !drawingNumber.trim() && !existingDrawingFor(s.id));
              return (
                <label
                  key={s.id}
                  className={`flex items-start gap-2 rounded-lg border p-3 text-sm ${
                    needsFinalCapture ? "border-warning/40 bg-warning-soft/40" : "border-line bg-surface"
                  } ${blocked ? "cursor-not-allowed opacity-60" : "cursor-pointer hover:bg-surface-sunken"}`}
                >
                  <input
                    type="checkbox"
                    className="mt-0.5"
                    checked={false}
                    disabled={blocked}
                    onChange={() => tickStage(s.id)}
                  />
                  <span>
                    <span className="font-medium">{s.name}</span>
                    {isReady && <span className="text-ink-subtle"> ({t("stage.readyGoods")})</span>}
                    {isCurrentAgain && <span className="text-ink-subtle"> — {t("stage.anotherPrintRun")}</span>}
                    {isReady && (
                      <span className="block text-2xs text-ink-subtle">
                        {finalCaptureComplete ? t("stage.readyGoodsReady") : t("stage.finalCaptureRequired")}
                      </span>
                    )}
                  </span>
                </label>
              );
            })}
          </div>

          {/* Recording the operation's own figures is an EXPLICIT, off-by-default choice: ticking a stage
              moves the job (and records nothing), while this switch says "and record what this operation
              consumed and produced". The units are validated server-side against the item's own
              configuration and are never converted. */}
          {!readyGoodsTarget && (
            <label className="mt-3 flex items-center gap-2 text-sm text-ink-muted">
              <input type="checkbox" checked={recordFigures} onChange={(e) => setRecordFigures(e.target.checked)} />
              {t("stage.recordFigures")}
            </label>
          )}

          {recordFigures && !readyGoodsTarget && (
            <div className="mt-2 grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3">
              <Field label={t("stage.outputKg")}>
                <Input type="number" min={0} step="0.01" value={outputKg} onChange={(e) => setOutputKg(e.target.value)} />
              </Field>
              <Field label={t("stage.outputMeter")}>
                <Input type="number" min={0} step="0.01" value={outputMeter} onChange={(e) => setOutputMeter(e.target.value)} />
              </Field>
              <Field label={t("stage.inputKg")}>
                <Input type="number" min={0} step="0.01" value={inputKg} onChange={(e) => setInputKg(e.target.value)} />
              </Field>
              <Field label={t("stage.inputMeter")}>
                <Input type="number" min={0} step="0.01" value={inputMeter} onChange={(e) => setInputMeter(e.target.value)} />
              </Field>
              <Field label={t("stage.separatesKg")}>
                <Input type="number" min={0} step="0.01" value={separatesKg} onChange={(e) => setSeparatesKg(e.target.value)} />
              </Field>
              <Field label={t("stage.separatesMeter")}>
                <Input type="number" min={0} step="0.01" value={separatesMeter} onChange={(e) => setSeparatesMeter(e.target.value)} />
              </Field>
              <Field label={t("stage.secondGradeKg")}>
                <Input type="number" min={0} step="0.01" value={secondGradeKg} onChange={(e) => setSecondGradeKg(e.target.value)} />
              </Field>
              <Field label={t("stage.secondGradeMeter")}>
                <Input type="number" min={0} step="0.01" value={secondGradeMeter} onChange={(e) => setSecondGradeMeter(e.target.value)} />
              </Field>
              <Field label={t("stage.secondGradePieceCount", "عدد أتواب الدرجة الثانية")}>
                <Input type="number" min={0} step="1" value={secondGradePieceCount} onChange={(e) => setSecondGradePieceCount(e.target.value)} />
              </Field>
            </div>
          )}

          <div className="mt-3">
            <Field label={t("common.notes", "ملاحظات")}>
              <Input value={notes} onChange={(e) => setNotes(e.target.value)} />
            </Field>
          </div>

          {isAnotherPrintRunHintShown && (
            <p className="mt-2 text-2xs text-brand-700">{t("stage.anotherPrintRunHint")}</p>
          )}
        </div>
      ) : (
        <p className="text-sm text-ink-subtle">{t("stage.locked")}</p>
      )}
    </Card>
  );
}

