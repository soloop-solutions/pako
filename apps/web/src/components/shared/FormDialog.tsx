import { useCallback, useRef, useState } from "react";
import { useIntl } from "react-intl";

import {
  Dialog,
  DialogContent,
  DraggableDialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Button } from "@/components/ui/button";

type FormDialogSize = "sm" | "md" | "lg" | "xl" | "full";

const sizeClasses: Record<FormDialogSize, string> = {
  sm: "sm:max-w-md",
  md: "sm:max-w-2xl",
  lg: "sm:max-w-4xl",
  xl: "sm:max-w-6xl",
  full: "sm:max-w-7xl",
};

interface FormDialogProps {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  title: string;
  description?: string;
  size?: FormDialogSize;
  /** Whether the form has unsaved changes. When true, closing shows a confirmation. */
  dirty?: boolean;
  /** Draggable by its header with a lighter overlay so the page behind is visible. */
  draggable?: boolean;
  /**
   * Sticky footer content (typically action buttons).
   * When provided the dialog body scrolls independently and the footer
   * stays pinned at the bottom, always visible even on tall forms.
   */
  footer?: React.ReactNode;
  children: React.ReactNode;
}

function FormDialogContent({ draggable, size = "md", footer, title, description, children }: {
  draggable: boolean; size?: FormDialogSize; footer?: React.ReactNode;
  title: string; description?: string; children: React.ReactNode;
}) {
  const ContentSlot = draggable ? DraggableDialogContent : DialogContent;
  const cls = `${footer ? "flex flex-col overflow-hidden" : "overflow-y-auto scrollbar-brand"} ${size === "full" ? "max-h-[calc(100vh-2rem)]" : "max-h-[90vh]"} ${sizeClasses[size]}`;
  const preventPopoverClose = (e: { target: unknown; preventDefault: () => void }) => {
    const target = e.target as HTMLElement | null;
    if (target?.closest("[data-radix-popper-content-wrapper]") || target?.closest("[data-pako-overlay]")) {
      e.preventDefault();
    }
  };
  return (
    <ContentSlot className={cls} onPointerDownOutside={preventPopoverClose}>
      <DialogHeader>
        <DialogTitle>{title}</DialogTitle>
        {description && <DialogDescription>{description}</DialogDescription>}
      </DialogHeader>
      {footer ? (
        <>
          <div className="min-h-0 flex-1 overflow-y-auto scrollbar-brand -mx-6 px-6">
            {children}
          </div>
          <div className="flex-shrink-0 border-t bg-background pt-4 -mx-6 px-6 -mb-6 pb-6">
            {footer}
          </div>
        </>
      ) : (
        children
      )}
    </ContentSlot>
  );
}

export function FormDialog({
  open,
  onOpenChange,
  title,
  description,
  size = "md",
  dirty = false,
  draggable = false,
  footer,
  children,
}: FormDialogProps) {
  const intl = useIntl();
  const [confirmOpen, setConfirmOpen] = useState(false);
  const pendingClose = useRef(false);

  const handleOpenChange = useCallback(
    (next: boolean) => {
      if (!next && dirty) {
        pendingClose.current = true;
        setConfirmOpen(true);
        return;
      }
      onOpenChange(next);
    },
    [dirty, onOpenChange],
  );

  const handleDiscard = useCallback(() => {
    setConfirmOpen(false);
    pendingClose.current = false;
    onOpenChange(false);
  }, [onOpenChange]);

  const handleContinue = useCallback(() => {
    setConfirmOpen(false);
    pendingClose.current = false;
  }, []);

  return (
    <>
      <Dialog open={open} onOpenChange={handleOpenChange}>
        <FormDialogContent draggable={draggable} size={size} footer={footer} title={title} description={description}>
          {children}
        </FormDialogContent>
      </Dialog>

      {/* Unsaved changes confirmation */}
      <Dialog open={confirmOpen} onOpenChange={setConfirmOpen}>
        <DialogContent className="sm:max-w-md">
          <DialogHeader>
            <DialogTitle>{intl.formatMessage({ id: "formDialog.unsavedTitle" })}</DialogTitle>
            <DialogDescription>
              {intl.formatMessage({ id: "formDialog.unsavedDescription" })}
            </DialogDescription>
          </DialogHeader>
          <div className="flex justify-end gap-2 pt-2">
            <Button variant="outline" onClick={handleContinue}>
              {intl.formatMessage({ id: "formDialog.continueEditing" })}
            </Button>
            <Button variant="destructive" onClick={handleDiscard}>
              {intl.formatMessage({ id: "formDialog.discard" })}
            </Button>
          </div>
        </DialogContent>
      </Dialog>
    </>
  );
}
