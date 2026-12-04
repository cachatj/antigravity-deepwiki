"use client"

import * as React from "react"
import Link from "next/link"
import { useTranslations } from "next-intl"
import { MessageCircleOff, X } from "lucide-react"
import { BottomAskBar } from "./bottom-ask-bar"
import { ChatPanel, PendingChatSubmission } from "./chat-panel"
import { getChatConfig, DocContext, CatalogItem, ChatMode } from "@/lib/chat-api"

/**
 * Chat assistant props
 */
export interface ChatAssistantProps {
  /** Document context */
  context: DocContext
  /** App ID (embed mode) */
  appId?: string
  /** Custom icon URL */
  iconUrl?: string
}

/**
 * Chat assistant component
 * 
 * Combines the DeepWiki-style bottom Ask bar and slide-over chat panel,
 * managing expanded/collapsed state and forwarding questions submitted from the bar.
 */
export function ChatAssistant({
  context,
  appId,
}: ChatAssistantProps) {
  const t = useTranslations("chat")
  const [isOpen, setIsOpen] = React.useState(false)
  const [isEnabled, setIsEnabled] = React.useState(false)
  const [isLoading, setIsLoading] = React.useState(true)
  const [configError, setConfigError] = React.useState(false)
  const [isDismissed, setIsDismissed] = React.useState(false)
  const [mode, setMode] = React.useState<ChatMode>("standard")
  const [messageCount, setMessageCount] = React.useState(0)
  const [pendingSubmission, setPendingSubmission] = React.useState<PendingChatSubmission | null>(null)
  const submissionIdRef = React.useRef(0)

  // Load config to check whether the feature is enabled
  React.useEffect(() => {
    const checkEnabled = async () => {
      try {
        const config = await getChatConfig()
        setIsEnabled(config.isEnabled)
        setConfigError(false)
        if (!config.isEnabled) {
          console.warn("[ChatAssistant] Chat assistant is disabled by /api/v1/chat/config (isEnabled=false). Configure models in /admin/chat-assistant.")
        }
      } catch (err) {
        console.error(t("assistant.loadConfigFailed"), err)
        setIsEnabled(false)
        setConfigError(true)
      } finally {
        setIsLoading(false)
      }
    }

    checkEnabled()
  }, [t])

  const handleOpen = React.useCallback(() => {
    setIsOpen(true)
  }, [])

  const handleClose = React.useCallback(() => {
    setIsOpen(false)
  }, [])

  const handleBarSubmit = React.useCallback((question: string, submitMode: ChatMode) => {
    submissionIdRef.current += 1
    setMode(submitMode)
    setPendingSubmission({
      id: submissionIdRef.current,
      text: question,
      mode: submitMode,
    })
    setIsOpen(true)
  }, [])

  const handlePendingSubmissionHandled = React.useCallback(() => {
    setPendingSubmission(null)
  }, [])

  // Don't render while loading
  if (isLoading) {
    return null
  }

  return (
    <>
      {!isOpen && isEnabled && (
        <BottomAskBar
          enabled={isEnabled}
          owner={context.owner}
          repo={context.repo}
          mode={mode}
          onModeChange={setMode}
          onSubmit={handleBarSubmit}
          onOpenPanel={handleOpen}
          messageCount={messageCount}
        />
      )}
      {!isOpen && !isEnabled && !isDismissed && (
        <div
          className="fixed bottom-5 left-1/2 z-40 -translate-x-1/2 pointer-events-none"
          data-testid="chat-disabled-notice"
        >
          <div className="pointer-events-auto flex items-center gap-2 rounded-full border border-border/80 bg-background/90 px-3.5 py-1.5 text-xs text-muted-foreground shadow-md backdrop-blur-md">
            <MessageCircleOff className="h-3.5 w-3.5 shrink-0" />
            <span>
              {configError ? t("assistant.loadConfigFailed") : t("assistant.disabledPrompt")}
            </span>
            <Link
              href="/admin/chat-assistant"
              className="font-medium text-primary underline-offset-4 hover:underline"
            >
              {t("assistant.configureLink")}
            </Link>
            <button
              type="button"
              onClick={() => setIsDismissed(true)}
              aria-label={t("assistant.dismiss")}
              className="ml-0.5 rounded-full p-0.5 text-muted-foreground/70 hover:bg-muted hover:text-foreground transition-colors"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>
        </div>
      )}
      <ChatPanel
        isOpen={isOpen}
        onClose={handleClose}
        context={context}
        appId={appId}
        pendingSubmission={pendingSubmission}
        onPendingSubmissionHandled={handlePendingSubmissionHandled}
        onMessageCountChange={setMessageCount}
      />
    </>
  )
}

/**
 * Build CatalogItem from RepoTreeNode
 */
export interface RepoTreeNode {
  title: string
  slug: string
  children?: RepoTreeNode[]
}

export function buildCatalogMenu(nodes: RepoTreeNode[]): CatalogItem[] {
  return nodes.map(node => ({
    title: node.title,
    path: node.slug,
    children: node.children ? buildCatalogMenu(node.children) : undefined,
  }))
}
