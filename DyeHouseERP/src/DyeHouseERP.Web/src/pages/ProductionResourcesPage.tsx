import { useMemo, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  MachinesApi, ProductionShiftsApi, ProductionStagesApi,
  type Machine, type ProductionShift
} from "@/api/client";
import { PageHeader, Card, Button, Input, Badge, SearchInput } from "@/components/ui";
import { useI18n } from "@/i18n";

type MachineDraft = { code: string; name: string; notes: string; stageDefinitionIds: string[] };
type ShiftDraft = { code: string; name: string; sequence: string };
type MachineEditDraft = { name: string; notes: string };
type ShiftEditDraft = { name: string; sequence: string };

const emptyMachine = (): MachineDraft => ({ code: "", name: "", notes: "", stageDefinitionIds: [] });
const emptyShift = (): ShiftDraft => ({ code: "", name: "", sequence: "1" });

export default function ProductionResourcesPage() {
  const { t } = useI18n();
  const qc = useQueryClient();
  const [tab, setTab] = useState<"machines" | "shifts">("machines");
  const [search, setSearch] = useState("");
  const [showMachineForm, setShowMachineForm] = useState(false);
  const [machineDraft, setMachineDraft] = useState<MachineDraft>(emptyMachine());
  const [editingMachineId, setEditingMachineId] = useState<string | null>(null);
  const [machineEdit, setMachineEdit] = useState<MachineEditDraft>({ name: "", notes: "" });
  const [mappingMachineId, setMappingMachineId] = useState<string | null>(null);
  const [mappingStageIds, setMappingStageIds] = useState<string[]>([]);
  const [showShiftForm, setShowShiftForm] = useState(false);
  const [shiftDraft, setShiftDraft] = useState<ShiftDraft>(emptyShift());
  const [editingShiftId, setEditingShiftId] = useState<string | null>(null);
  const [shiftEdit, setShiftEdit] = useState<ShiftEditDraft>({ name: "", sequence: "1" });
  const [error, setError] = useState<string | null>(null);

  const { data: machines, isLoading: machinesLoading, isError: machinesError } = useQuery({
    queryKey: ["machines"],
    queryFn: () => MachinesApi.list()
  });
  const { data: shifts, isLoading: shiftsLoading, isError: shiftsError } = useQuery({
    queryKey: ["production-shifts"],
    queryFn: () => ProductionShiftsApi.list()
  });
  const { data: stages } = useQuery({
    queryKey: ["production-stages"],
    queryFn: () => ProductionStagesApi.list()
  });

  const visibleMachines = useMemo(() => {
    const term = search.trim().toLocaleLowerCase();
    return (machines ?? []).filter((machine) =>
      !term || [machine.code, machine.name, ...machine.stageNames]
        .some((value) => value.toLocaleLowerCase().includes(term))
    );
  }, [machines, search]);
  const visibleShifts = useMemo(() => {
    const term = search.trim().toLocaleLowerCase();
    return (shifts ?? []).filter((shift) =>
      !term || [shift.code, shift.name, String(shift.sequence)]
        .some((value) => value.toLocaleLowerCase().includes(term))
    );
  }, [shifts, search]);

  const invalidateMachines = () => qc.invalidateQueries({ queryKey: ["machines"] });
  const invalidateShifts = () => qc.invalidateQueries({ queryKey: ["production-shifts"] });
  const apiError = (err: ApiErrorLike) =>
    err?.response?.data?.detail ?? err?.response?.data?.title ?? t("common.error");

  const createMachine = useMutation({
    mutationFn: () => MachinesApi.create({
      code: machineDraft.code.trim(),
      name: machineDraft.name.trim(),
      notes: machineDraft.notes.trim() || undefined,
      stageDefinitionIds: machineDraft.stageDefinitionIds
    }),
    onSuccess: () => {
      invalidateMachines();
      setShowMachineForm(false);
      setMachineDraft(emptyMachine());
      setError(null);
    },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });
  const updateMachine = useMutation({
    mutationFn: (id: string) => MachinesApi.update(id, {
      name: machineEdit.name.trim(),
      notes: machineEdit.notes.trim() || null
    }),
    onSuccess: () => {
      invalidateMachines();
      setEditingMachineId(null);
      setError(null);
    },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });
  const saveMachineStages = useMutation({
    mutationFn: () => MachinesApi.setStages(mappingMachineId!, mappingStageIds),
    onSuccess: () => {
      invalidateMachines();
      setMappingMachineId(null);
      setError(null);
    },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });
  const activateMachine = useMutation({
    mutationFn: ({ id, isActive }: { id: string; isActive: boolean }) => MachinesApi.setActive(id, isActive),
    onSuccess: () => { invalidateMachines(); setError(null); },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });

  const createShift = useMutation({
    mutationFn: () => ProductionShiftsApi.create({
      code: shiftDraft.code.trim(),
      name: shiftDraft.name.trim(),
      sequence: Number(shiftDraft.sequence)
    }),
    onSuccess: () => {
      invalidateShifts();
      setShowShiftForm(false);
      setShiftDraft(emptyShift());
      setError(null);
    },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });
  const updateShift = useMutation({
    mutationFn: (id: string) => ProductionShiftsApi.update(id, {
      name: shiftEdit.name.trim(),
      sequence: Number(shiftEdit.sequence)
    }),
    onSuccess: () => {
      invalidateShifts();
      setEditingShiftId(null);
      setError(null);
    },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });
  const activateShift = useMutation({
    mutationFn: ({ id, isActive }: { id: string; isActive: boolean }) => ProductionShiftsApi.setActive(id, isActive),
    onSuccess: () => { invalidateShifts(); setError(null); },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });

  const beginMachineEdit = (machine: Machine) => {
    setEditingMachineId(machine.id);
    setMachineEdit({ name: machine.name, notes: machine.notes ?? "" });
    setError(null);
  };
  const beginStageMapping = (machine: Machine) => {
    setMappingMachineId(machine.id);
    setMappingStageIds([...machine.stageDefinitionIds]);
    setError(null);
  };
  const beginShiftEdit = (shift: ProductionShift) => {
    setEditingShiftId(shift.id);
    setShiftEdit({ name: shift.name, sequence: String(shift.sequence) });
    setError(null);
  };

  const pageAction = tab === "machines"
    ? <Button onClick={() => setShowMachineForm((value) => !value)}>{showMachineForm ? t("common.cancel") : t("prodResources.machineNew")}</Button>
    : <Button onClick={() => setShowShiftForm((value) => !value)}>{showShiftForm ? t("common.cancel") : t("prodResources.shiftNew")}</Button>;

  return (
    <>
      <PageHeader
        title={t("prodResources.title")}
        subtitle={t("prodResources.subtitle")}
        action={pageAction}
      />

      <div className="mb-4 flex flex-wrap items-center justify-between gap-3">
        <div className="flex items-center gap-2">
          <Button variant={tab === "machines" ? "primary" : "ghost"} onClick={() => { setTab("machines"); setSearch(""); setError(null); }}>
            {t("prodResources.machines")}
          </Button>
          <Button variant={tab === "shifts" ? "primary" : "ghost"} onClick={() => { setTab("shifts"); setSearch(""); setError(null); }}>
            {t("prodResources.shifts")}
          </Button>
        </div>
        <SearchInput value={search} onChange={(event) => setSearch(event.target.value)} placeholder={t("common.searchPlaceholder")} />
      </div>

      {error && <p className="form-error mb-4" role="alert">{error}</p>}

      {tab === "machines" && (
        <>
          {showMachineForm && (
            <Card className="card-pad mb-5">
              <form className="space-y-4" onSubmit={(event) => { event.preventDefault(); createMachine.mutate(); }}>
                <div className="grid grid-cols-1 gap-3 sm:grid-cols-2">
                  <div>
                    <label className="field-label">{t("prodResources.machineCode")}</label>
                    <Input value={machineDraft.code} onChange={(event) => setMachineDraft((draft) => ({ ...draft, code: event.target.value }))} required maxLength={30} />
                  </div>
                  <div>
                    <label className="field-label">{t("prodResources.machineName")}</label>
                    <Input value={machineDraft.name} onChange={(event) => setMachineDraft((draft) => ({ ...draft, name: event.target.value }))} required maxLength={200} />
                  </div>
                </div>
                <div>
                  <label className="field-label">{t("common.notes")}</label>
                  <Input value={machineDraft.notes} onChange={(event) => setMachineDraft((draft) => ({ ...draft, notes: event.target.value }))} maxLength={1000} />
                </div>
                <div>
                  <label className="field-label">{t("prodResources.machineStages")}</label>
                  <div className="grid grid-cols-1 gap-2 rounded-xl border border-line p-3 sm:grid-cols-2 lg:grid-cols-3">
                    {(stages ?? []).filter((stage) => stage.isActive).map((stage) => (
                      <label key={stage.id} className="flex items-center gap-2 text-sm text-ink">
                        <input
                          type="checkbox"
                          checked={machineDraft.stageDefinitionIds.includes(stage.id)}
                          onChange={(event) => setMachineDraft((draft) => ({
                            ...draft,
                            stageDefinitionIds: event.target.checked
                              ? [...draft.stageDefinitionIds, stage.id]
                              : draft.stageDefinitionIds.filter((id) => id !== stage.id)
                          }))}
                        />
                        <span>{stage.sequence}. {stage.name}</span>
                      </label>
                    ))}
                  </div>
                </div>
                <div className="flex items-center gap-2">
                  <Button type="submit" disabled={createMachine.isPending}>{createMachine.isPending ? t("common.saving") : t("common.save")}</Button>
                  <Button type="button" variant="ghost" onClick={() => { setShowMachineForm(false); setMachineDraft(emptyMachine()); }}>{t("common.cancel")}</Button>
                </div>
              </form>
            </Card>
          )}

          <Card>
            <div className="overflow-x-auto">
              <table className="table">
                <thead><tr>
                  <th>{t("common.code")}</th><th>{t("common.name")}</th><th>{t("prodResources.machineStages")}</th><th>{t("common.status")}</th><th>{t("common.actions")}</th>
                </tr></thead>
                <tbody>
                  {machinesLoading && <tr><td colSpan={5} className="py-6 text-center text-ink-subtle">{t("common.loading")}</td></tr>}
                  {machinesError && <tr><td colSpan={5} className="py-6 text-center text-danger-ink">{t("common.error")}</td></tr>}
                  {!machinesLoading && !machinesError && visibleMachines.length === 0 && <tr><td colSpan={5} className="py-6 text-center text-ink-subtle">{t("common.empty")}</td></tr>}
                  {visibleMachines.map((machine) => (
                    <tr key={machine.id} className="border-b border-line last:border-0 hover:bg-surface-sunken">
                      <td className="font-semibold ltr-nums">{machine.code}</td>
                      <td>
                        {editingMachineId === machine.id ? (
                          <div className="min-w-48 space-y-2">
                            <Input value={machineEdit.name} onChange={(event) => setMachineEdit((draft) => ({ ...draft, name: event.target.value }))} required />
                            <Input value={machineEdit.notes} onChange={(event) => setMachineEdit((draft) => ({ ...draft, notes: event.target.value }))} placeholder={t("common.notes")} />
                          </div>
                        ) : (
                          <div>
                            <div className="font-medium">{machine.name}</div>
                            {machine.notes && <div className="text-xs text-ink-subtle">{machine.notes}</div>}
                          </div>
                        )}
                      </td>
                      <td className="text-sm text-ink-muted">{machine.stageNames.length ? machine.stageNames.join("، ") : "—"}</td>
                      <td><Badge tone={machine.isActive ? "green" : "gray"}>{machine.isActive ? t("common.active") : t("common.inactive")}</Badge></td>
                      <td>
                        <div className="flex flex-wrap items-center gap-1">
                          {editingMachineId === machine.id ? (
                            <>
                              <Button size="sm" disabled={updateMachine.isPending} onClick={() => updateMachine.mutate(machine.id)}>{t("common.save")}</Button>
                              <Button size="sm" variant="ghost" onClick={() => setEditingMachineId(null)}>{t("common.cancel")}</Button>
                            </>
                          ) : (
                            <Button size="sm" variant="ghost" onClick={() => beginMachineEdit(machine)}>{t("common.edit")}</Button>
                          )}
                          <Button size="sm" variant="ghost" onClick={() => beginStageMapping(machine)}>{t("prodResources.editStages")}</Button>
                          <Button size="sm" variant="ghost" onClick={() => activateMachine.mutate({ id: machine.id, isActive: !machine.isActive })}>
                            {machine.isActive ? t("common.deactivate") : t("common.activate")}
                          </Button>
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </Card>

          {mappingMachineId && (
            <Card className="card-pad mt-4">
              <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
                <h2 className="card-title">{t("prodResources.machineStages")}: {machines?.find((machine) => machine.id === mappingMachineId)?.name}</h2>
                <Button variant="ghost" onClick={() => setMappingMachineId(null)}>{t("common.cancel")}</Button>
              </div>
              <div className="grid grid-cols-1 gap-2 sm:grid-cols-2 lg:grid-cols-3">
                {(stages ?? []).map((stage) => (
                  <label key={stage.id} className="flex items-center gap-2 rounded-lg border border-line p-3 text-sm">
                    <input
                      type="checkbox"
                      checked={mappingStageIds.includes(stage.id)}
                      onChange={(event) => setMappingStageIds((current) => event.target.checked
                        ? [...current, stage.id]
                        : current.filter((id) => id !== stage.id))}
                    />
                    <span>{stage.sequence}. {stage.name}</span>
                    {!stage.isActive && <Badge tone="gray">{t("common.inactive")}</Badge>}
                  </label>
                ))}
              </div>
              <div className="mt-4">
                <Button disabled={saveMachineStages.isPending} onClick={() => saveMachineStages.mutate()}>
                  {saveMachineStages.isPending ? t("common.saving") : t("prodResources.saveStages")}
                </Button>
              </div>
            </Card>
          )}
        </>
      )}

      {tab === "shifts" && (
        <>
          {showShiftForm && (
            <Card className="card-pad mb-5">
              <form className="grid grid-cols-1 items-end gap-3 sm:grid-cols-4" onSubmit={(event) => { event.preventDefault(); createShift.mutate(); }}>
                <div>
                  <label className="field-label">{t("prodResources.shiftCode")}</label>
                  <Input value={shiftDraft.code} onChange={(event) => setShiftDraft((draft) => ({ ...draft, code: event.target.value }))} required maxLength={30} />
                </div>
                <div>
                  <label className="field-label">{t("prodResources.shiftName")}</label>
                  <Input value={shiftDraft.name} onChange={(event) => setShiftDraft((draft) => ({ ...draft, name: event.target.value }))} required maxLength={200} />
                </div>
                <div>
                  <label className="field-label">{t("prodResources.sequence")}</label>
                  <Input type="number" min={1} value={shiftDraft.sequence} onChange={(event) => setShiftDraft((draft) => ({ ...draft, sequence: event.target.value }))} required />
                </div>
                <div className="flex items-center gap-2">
                  <Button type="submit" disabled={createShift.isPending}>{createShift.isPending ? t("common.saving") : t("common.save")}</Button>
                  <Button type="button" variant="ghost" onClick={() => { setShowShiftForm(false); setShiftDraft(emptyShift()); }}>{t("common.cancel")}</Button>
                </div>
              </form>
            </Card>
          )}

          <Card>
            <div className="overflow-x-auto">
              <table className="table">
                <thead><tr>
                  <th>{t("prodResources.sequence")}</th><th>{t("common.code")}</th><th>{t("common.name")}</th><th>{t("common.status")}</th><th>{t("common.actions")}</th>
                </tr></thead>
                <tbody>
                  {shiftsLoading && <tr><td colSpan={5} className="py-6 text-center text-ink-subtle">{t("common.loading")}</td></tr>}
                  {shiftsError && <tr><td colSpan={5} className="py-6 text-center text-danger-ink">{t("common.error")}</td></tr>}
                  {!shiftsLoading && !shiftsError && visibleShifts.length === 0 && <tr><td colSpan={5} className="py-6 text-center text-ink-subtle">{t("common.empty")}</td></tr>}
                  {visibleShifts.map((shift) => (
                    <tr key={shift.id} className="border-b border-line last:border-0 hover:bg-surface-sunken">
                      <td className="ltr-nums">{editingShiftId === shift.id
                        ? <Input type="number" min={1} value={shiftEdit.sequence} onChange={(event) => setShiftEdit((draft) => ({ ...draft, sequence: event.target.value }))} />
                        : shift.sequence}</td>
                      <td className="font-semibold ltr-nums">{shift.code}</td>
                      <td>{editingShiftId === shift.id
                        ? <Input value={shiftEdit.name} onChange={(event) => setShiftEdit((draft) => ({ ...draft, name: event.target.value }))} required />
                        : shift.name}</td>
                      <td><Badge tone={shift.isActive ? "green" : "gray"}>{shift.isActive ? t("common.active") : t("common.inactive")}</Badge></td>
                      <td>
                        <div className="flex flex-wrap items-center gap-1">
                          {editingShiftId === shift.id ? (
                            <>
                              <Button size="sm" disabled={updateShift.isPending} onClick={() => updateShift.mutate(shift.id)}>{t("common.save")}</Button>
                              <Button size="sm" variant="ghost" onClick={() => setEditingShiftId(null)}>{t("common.cancel")}</Button>
                            </>
                          ) : (
                            <Button size="sm" variant="ghost" onClick={() => beginShiftEdit(shift)}>{t("common.edit")}</Button>
                          )}
                          <Button size="sm" variant="ghost" onClick={() => activateShift.mutate({ id: shift.id, isActive: !shift.isActive })}>
                            {shift.isActive ? t("common.deactivate") : t("common.activate")}
                          </Button>
                        </div>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </Card>
        </>
      )}
    </>
  );
}
