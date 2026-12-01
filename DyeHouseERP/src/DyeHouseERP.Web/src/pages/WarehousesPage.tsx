import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { WarehousesApi } from "@/api/client";
import { PageHeader, Card, Button, Input, Badge, SearchInput } from "@/components/ui";
import { ExportButtons } from "@/components/ExportButtons";
import { WarehousesExports } from "@/api/exports";
import { useI18n } from "@/i18n";

/** `value` is the technical WarehouseKind sent to the API - only the label is translated. */
const kinds = [
  { value: "RawMaterial", labelKey: "wh.kind.RawMaterial" },
  { value: "ReadyGoods", labelKey: "wh.kind.ReadyGoods" }
];

export default function WarehousesPage() {
  const { t } = useI18n();
    const [error, setError] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  /** The row being renamed in place (name only - see the note on Kind below). */
  const [editingId, setEditingId] = useState<string | null>(null);
  const [editName, setEditName] = useState("");

  const qc = useQueryClient();
  const invalidate = () => qc.invalidateQueries({ queryKey: ["warehouses"] });

  const { data: warehouses, isLoading, isError } = useQuery({
    queryKey: ["warehouses", search],
    queryFn: () => WarehousesApi.list({ search: search.trim() || undefined })
  });

  const apiError = (err: ApiErrorLike) =>
    err?.response?.data?.detail ?? err?.response?.data?.title ?? t("common.error");

  /**
   * Renaming a warehouse. Only the NAME is editable: the Kind decides whether the
   * stock inside is customer-owned or factory-owned, so reinterpreting it would
   * silently reinterpret every balance the warehouse already holds - which is why the
   * import flow is create-only too. The current Kind is sent back unchanged.
   */
  const renameMutation = useMutation({
    mutationFn: ({ id, kind }: { id: string; kind: string }) => WarehousesApi.update(id, { name: editName, kind }),
    onSuccess: () => {
      invalidate();
      setEditingId(null);
      setEditName("");
      setError(null);
    },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });

  /**
   * Deactivation is the delete substitute. Nothing is removed: existing movements,
   * balances and documents keep pointing at this warehouse and stay readable, and the
   * warehouse simply stops being offered for new operations.
   */
  const activeMutation = useMutation({
    mutationFn: ({ id, isActive }: { id: string; isActive: boolean }) => WarehousesApi.setActive(id, isActive),
    onSuccess: () => { invalidate(); setError(null); },
    onError: (err: ApiErrorLike) => setError(apiError(err))
  });

  /** A kind the catalogue does not know (data written by another client) falls back to its raw value. */
  const visibleWarehouses = (warehouses ?? []).filter((w) => w.kind === "RawMaterial" || w.kind === "ReadyGoods");

  const kindLabel = (k: string) => {
    const known = kinds.find((x) => x.value === k);
    return known ? t(known.labelKey) : k;
  };

  return (
    <>
      <PageHeader
        title={t("nav.warehouses")}
        subtitle={t("wh.masterSubtitle")}
        action={
          <ExportButtons
            excel={{ action: WarehousesExports.excel }}
            pdf={{ action: WarehousesExports.pdf }}
          />
        }
      />

      <div className="flex flex-wrap items-center gap-3 mb-4">
        <SearchInput
          value={search}
          onChange={(e) => setSearch(e.target.value)}
          placeholder={t("common.searchPlaceholder")}
          aria-label={t("common.search")}
          className="w-full sm:w-72"
        />
      </div>

      {error && <p className="form-error mb-4" role="alert">{error}</p>}


      <Card>
        <table className="table">
          <thead>
            <tr>
              <th>{t("common.code")}</th>
              <th>{t("common.name")}</th>
              <th>{t("common.type")}</th>
              <th>{t("common.status")}</th>
              <th>{t("common.actions")}</th>
            </tr>
          </thead>
          <tbody>
            {isLoading && (
              <tr><td colSpan={5} className="px-4 py-6 text-center text-ink-subtle">{t("common.loading")}</td></tr>
            )}
            {isError && (
              <tr><td colSpan={5} className="px-4 py-6 text-center text-danger-ink">{t("common.error")}</td></tr>
            )}
            {!isLoading && !isError && visibleWarehouses.length === 0 && (
              <tr><td colSpan={5} className="px-4 py-6 text-center text-ink-subtle">{t("common.empty")}</td></tr>
            )}
            {visibleWarehouses.map((w) => (
              <tr key={w.id} className="border-b border-line last:border-0 hover:bg-surface-sunken">
                <td className="font-medium ltr-nums">{w.code}</td>
                <td>
                  {editingId === w.id ? (
                    <Input
                      value={editName}
                      onChange={(e) => setEditName(e.target.value)}
                      maxLength={200}
                      aria-label={t("common.name")}
                      autoFocus
                    />
                  ) : (
                    w.name
                  )}
                </td>
                <td>
                  {/* The Kind is deliberately NOT editable here: it decides whether the stock is
                      customer-owned or factory-owned, so changing it would silently reinterpret every
                      balance this warehouse already holds (the same reason the import flow is
                      create-only). Only the name is editable - see renameMutation. */}
                  <Badge tone="blue">{kindLabel(w.kind)}</Badge>
                </td>
                <td>
                  <Badge tone={w.isActive ? "green" : "gray"}>
                    {w.isActive ? t("common.active") : t("common.inactive")}
                  </Badge>
                </td>
                <td>
                  {editingId === w.id ? (
                    <div className="flex flex-wrap gap-1">
                      <Button
                        size="sm"
                        disabled={renameMutation.isPending || !editName.trim()}
                        onClick={() => renameMutation.mutate({ id: w.id, kind: w.kind })}
                      >
                        {renameMutation.isPending ? t("common.saving") : t("common.save")}
                      </Button>
                      <Button size="sm" variant="ghost" onClick={() => setEditingId(null)}>
                        {t("common.cancel")}
                      </Button>
                    </div>
                  ) : (
                    <div className="flex flex-wrap gap-1">
                      <Button
                        size="sm"
                        variant="ghost"
                        onClick={() => { setEditingId(w.id); setEditName(w.name); setError(null); }}
                      >
                        {t("common.edit")}
                      </Button>
                      {w.isActive ? (
                        <Button
                          size="sm"
                          variant="ghost"
                          disabled={activeMutation.isPending}
                          onClick={() => activeMutation.mutate({ id: w.id, isActive: false })}
                        >
                          {t("common.deactivate")}
                        </Button>
                      ) : (
                        <Button
                          size="sm"
                          variant="ghost"
                          disabled={activeMutation.isPending}
                          onClick={() => activeMutation.mutate({ id: w.id, isActive: true })}
                        >
                          {t("common.activate")}
                        </Button>
                      )}
                    </div>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </Card>
    </>
  );
}
