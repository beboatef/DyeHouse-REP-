import { useEffect, useRef, useState } from "react";
import { AlertTriangle } from "lucide-react";
import { Button, Textarea } from "@/components/ui";

/**
 * The one cancellation dialog used by every document that is corrected instead of
 * deleted (customer transfers, stock adjustments, and anything added later).
 *
 * Why a component and not a `window.prompt`: a cancellation posts a real reversal
 * into the ledger, so the reason is a stored, auditable field - not an optional
 * note - and the person needs to see exactly which document they are reversing
 * before it happens. Copy is passed in from the page so each module names the
 * document in its own words.
 */
export function CancelDocumentDialog({
  open,
  title,
  documentNumber,
  description,
  confirmLabel = "تأكيد الإلغاء",
  closeLabel = "رجوع",
  reasonLabel = "سبب الإلغاء (مطلوب)",
  reasonPlaceholder = "اذكر سبب إلغاء المستند...",
  pending = false,
  error,
  onClose,
  onConfirm
}: {
  open: boolean;
  title: string;
  documentNumber: string;
  /** What cancelling will actually do to the numbers, in the module's own words. */
  description: string;
  confirmLabel?: string;
  closeLabel?: string;
  reasonLabel?: string;
  reasonPlaceholder?: string;
  pending?: boolean;
  error?: string | null;
  onClose: () => void;
  onConfirm: (reason: string) => void;
}) {
  const [reason, setReason] = useState("");
  const fieldRef = useRef<HTMLTextAreaElement | null>(null);

  // A fresh dialog starts empty; a cancelled-and-reopened one must never keep the
  // previous document's reason.
  useEffect(() => {
    if (!open) {
      setReason("");
      return;
    }
    const id = window.setTimeout(() => fieldRef.current?.focus(), 0);
    return () => window.clearTimeout(id);
  }, [open]);

  useEffect(() => {
    if (!open) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !pending) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [open, pending, onClose]);

  if (!open) return null;

  return (
    <div className="no-print fixed inset-0 z-[60] flex items-center justify-center p-4">
      <button
        className="absolute inset-0 animate-fade-in bg-[#0f172a]/55"
        onClick={() => !pending && onClose()}
        aria-label={closeLabel}
        aria-hidden="true"
        tabIndex={-1}
      />
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="cancel-document-title"
        className="animate-pop-in relative w-full max-w-md rounded-2xl border border-line bg-surface p-5 shadow-pop"
      >
        <div className="flex items-start gap-3">
          <span className="flex h-9 w-9 shrink-0 items-center justify-center rounded-xl bg-danger-soft text-danger-ink">
            <AlertTriangle size={18} aria-hidden="true" />
          </span>
          <div className="min-w-0 flex-1">
            <h2 id="cancel-document-title" className="card-title">
              {title}
            </h2>
            <p className="mt-0.5 ltr-nums text-xs font-semibold text-ink-muted">{documentNumber}</p>
          </div>
        </div>

        <p className="mt-3 text-sm text-ink-muted">{description}</p>

        <div className="mt-4">
          <label htmlFor="cancel-document-reason" className="field-label">
            {reasonLabel}
          </label>
          <Textarea
            id="cancel-document-reason"
            ref={fieldRef}
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            placeholder={reasonPlaceholder}
            maxLength={1000}
            className="min-h-[84px]"
          />
        </div>

        {error && <p className="field-error mt-2">{error}</p>}

        <div className="mt-4 flex flex-wrap items-center justify-end gap-2">
          <Button variant="secondary" onClick={onClose} disabled={pending}>
            {closeLabel}
          </Button>
          <Button
            variant="danger"
            disabled={pending || reason.trim().length === 0}
            onClick={() => onConfirm(reason.trim())}
          >
            {pending ? "جارٍ الإلغاء..." : confirmLabel}
          </Button>
        </div>
      </div>
    </div>
  );
}
