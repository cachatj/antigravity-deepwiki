"use client"

import * as React from "react"
import { useTranslations } from "next-intl"
import {
  ArrowRight,
  ChevronDown,
  MessageCircle,
  MessageSquareText,
  Microscope,
  Check,
} from "lucide-react"
import { cn } from "@/lib/utils"
import { ChatMode } from "@/lib/chat-api"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu"

export interface BottomAskBarProps {
  /** Whether the chat assistant feature is enabled */
  enabled: boolean
  /** Repository owner */
  owner: string
  /** Repository name */
  repo: string
  /** Selected chat mode */
  mode: ChatMode
  /** Callback when mode changes */
  onModeChange: (mode: ChatMode) => void
  /** Callback when the user submits a question */
  onSubmit: (question: string, mode: ChatMode) => void
  /** Callback to open the chat panel without sending a new prompt */
  onOpenPanel: () => void
  /** Number of messages currently in the conversation history */
  messageCount?: number
  /** Custom class name */
  className?: string
}

/**
 * DeepWiki-style floating bottom chat bar pinned to the bottom of wiki pages.
 * Submitting a question opens the ChatPanel and streams the grounded response.
 */
export function BottomAskBar({
  enabled,
  owner,
  repo,
  mode,
  onModeChange,
  onSubmit,
  onOpenPanel,
  messageCount = 0,
  className,
}: BottomAskBarProps) {
  const t = useTranslations("chat")
  const [value, setValue] = React.useState("")
  const textareaRef = React.useRef<HTMLTextAreaElement>(null)

  const repoLabel = owner && repo ? `${owner}/${repo}` : ""
  const trimmed = value.trim()
  const canSubmit = trimmed.length > 0

  // Auto-resize textarea smoothly up to 120px
  React.useEffect(() => {
    const el = textareaRef.current
    if (!el) return
    el.style.height = "auto"
    el.style.height = `${Math.min(el.scrollHeight, 120)}px`
  }, [value])

  if (!enabled) {
    return null
  }

  const handleSubmit = () => {
    if (!canSubmit) return
    const question = trimmed
    setValue("")
    onSubmit(question, mode)
  }

  const handleKeyDown = (e: React.KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === "Enter" && !e.shiftKey) {
      e.preventDefault()
      handleSubmit()
    }
  }

  const placeholder =
    mode === "deep_research"
      ? t("askBar.deepResearchPlaceholder", { repo: repoLabel })
      : t("askBar.placeholder", { repo: repoLabel })

  return (
    <div
      className={cn(
        "fixed bottom-5 left-1/2 z-40 w-[calc(100%-2rem)] max-w-2xl -translate-x-1/2",
        "pointer-events-none",
        className
      )}
      data-testid="bottom-ask-bar"
    >
      <div
        className={cn(
          "pointer-events-auto rounded-2xl border border-border/80",
          "bg-background/95 backdrop-blur-md shadow-xl",
          "transition-shadow duration-200 focus-within:border-primary/50 focus-within:ring-2 focus-within:ring-primary/15"
        )}
      >
        {/* Text input */}
        <div className="px-4 pt-3 pb-2">
          <textarea
            ref={textareaRef}
            value={value}
            onChange={(e) => setValue(e.target.value)}
            onKeyDown={handleKeyDown}
            placeholder={placeholder}
            rows={1}
            aria-label={placeholder}
            className={cn(
              "w-full resize-none border-0 bg-transparent p-0",
              "text-sm leading-6 text-foreground placeholder:text-muted-foreground/70",
              "focus:outline-none focus:ring-0",
              "min-h-[28px] max-h-[120px] overflow-y-auto"
            )}
          />
        </div>

        {/* Bottom toolbar */}
        <div className="flex items-center justify-between gap-2 border-t border-border/60 px-3 py-2">
          <div className="flex items-center gap-2">
            {/* Mode selector: Ask / Deep Research */}
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <button
                  type="button"
                  aria-label={t("askBar.modeSelector")}
                  className={cn(
                    "inline-flex items-center gap-1.5 rounded-lg px-2.5 py-1 text-xs font-medium",
                    "text-muted-foreground hover:bg-muted hover:text-foreground transition-colors",
                    mode === "deep_research" && "bg-primary/10 text-primary hover:bg-primary/15 hover:text-primary"
                  )}
                >
                  {mode === "deep_research" ? (
                    <Microscope className="h-3.5 w-3.5" />
                  ) : (
                    <MessageSquareText className="h-3.5 w-3.5" />
                  )}
                  <span>
                    {mode === "deep_research"
                      ? t("askBar.modeDeepResearch")
                      : t("askBar.modeAsk")}
                  </span>
                  <ChevronDown className="h-3 w-3 opacity-70" />
                </button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="start" side="top" className="w-56">
                <DropdownMenuItem
                  onClick={() => onModeChange("standard")}
                  className="flex items-start gap-2.5 py-2"
                >
                  <MessageSquareText className="mt-0.5 h-4 w-4 shrink-0 text-muted-foreground" />
                  <div className="flex-1 min-w-0">
                    <div className="flex items-center justify-between text-xs font-medium">
                      <span>{t("askBar.modeAsk")}</span>
                      {mode === "standard" && <Check className="h-3.5 w-3.5 text-primary" />}
                    </div>
                    <p className="text-[11px] text-muted-foreground leading-snug">
                      {t("askBar.modeAskDescription")}
                    </p>
                  </div>
                </DropdownMenuItem>
                <DropdownMenuItem
                  onClick={() => onModeChange("deep_research")}
                  className="flex items-start gap-2.5 py-2"
                >
                  <Microscope className="mt-0.5 h-4 w-4 shrink-0 text-primary" />
                  <div className="flex-1 min-w-0">
                    <div className="flex items-center justify-between text-xs font-medium">
                      <span>{t("askBar.modeDeepResearch")}</span>
                      {mode === "deep_research" && <Check className="h-3.5 w-3.5 text-primary" />}
                    </div>
                    <p className="text-[11px] text-muted-foreground leading-snug">
                      {t("askBar.modeDeepResearchDescription")}
                    </p>
                  </div>
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>

            {/* Reopen active chat history button */}
            {messageCount > 0 && (
              <button
                type="button"
                onClick={onOpenPanel}
                className="inline-flex items-center gap-1 rounded-lg px-2 py-1 text-xs text-muted-foreground hover:bg-muted hover:text-foreground transition-colors"
                title={t("askBar.openHistory")}
              >
                <MessageCircle className="h-3.5 w-3.5" />
                <span>{t("askBar.openHistoryCount", { count: messageCount })}</span>
              </button>
            )}
          </div>

          {/* Submit arrow button */}
          <button
            type="button"
            onClick={handleSubmit}
            disabled={!canSubmit}
            aria-label={t("panel.send")}
            title={t("panel.send")}
            className={cn(
              "inline-flex h-8 w-8 items-center justify-center rounded-full transition-all",
              canSubmit
                ? "bg-primary text-primary-foreground hover:bg-primary/90 shadow-sm cursor-pointer"
                : "bg-muted text-muted-foreground/60 cursor-not-allowed"
            )}
          >
            <ArrowRight className="h-4 w-4" />
          </button>
        </div>
      </div>
    </div>
  )
}
