"use client";

import React, { useEffect, useState, useCallback, useMemo } from "react";
import { Card } from "@/components/ui/card";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { Badge } from "@/components/ui/badge";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import {
  getSettings,
  updateSettings,
  testModelConnection,
  SystemSetting,
  ModelConnectionTestResult,
} from "@/lib/admin-api";
import {
  Loader2,
  RefreshCw,
  Save,
  Settings,
  Shield,
  Bot,
  Globe,
  Plug,
  CheckCircle,
  XCircle,
} from "lucide-react";
import { toast } from "sonner";
import { useTranslations } from "@/hooks/use-translations";

const LM_STUDIO_LOCAL_ENDPOINT = "http://127.0.0.1:1234/v1";
const LM_STUDIO_DEFAULT_MODEL = "google/gemma-4-e4b";

type SettingGroupId = "default" | "aiContent" | "aiCatalog" | "aiTranslation" | "aiRuntime" | "aiOther";

interface SettingGroup {
  id: SettingGroupId;
  settings: SystemSetting[];
}

export default function AdminSettingsPage() {
  const [settings, setSettings] = useState<SystemSetting[]>([]);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [activeCategory, setActiveCategory] = useState("general");
  const [editedValues, setEditedValues] = useState<Record<string, string>>({});
  const [testingKey, setTestingKey] = useState<string | null>(null);
  const [connectionResults, setConnectionResults] = useState<Record<string, ModelConnectionTestResult>>({});
  const t = useTranslations();

  const categoryIcons: Record<string, React.ReactNode> = {
    general: <Globe className="h-4 w-4" />,
    ai: <Bot className="h-4 w-4" />,
    security: <Shield className="h-4 w-4" />,
  };

  const categoryLabels: Record<string, string> = {
    general: t('admin.settings.general'),
    ai: t('admin.settings.ai'),
    security: t('admin.settings.security'),
  };

  const requestTypeOptions = ["OpenAI", "OpenAIResponses", "Anthropic", "AzureOpenAI", "Gemini", "LMStudio"];

  const resolveAiGroupId = useCallback((key: string): SettingGroupId => {
    const upperKey = key.toUpperCase();
    if (upperKey.includes("TRANSLATION")) return "aiTranslation";
    if (upperKey.includes("CONTENT_") || upperKey === "WIKI_MAX_OUTPUT_TOKENS") return "aiContent";
    if (
      upperKey.includes("CATALOG") ||
      upperKey.includes("DIRECTORY_TREE") ||
      upperKey === "WIKI_LANGUAGES" ||
      upperKey === "WIKI_PROMPTS_DIRECTORY" ||
      upperKey === "WIKI_README_MAX_LENGTH"
    ) {
      return "aiCatalog";
    }
    if (upperKey.includes("PARALLEL") || upperKey.includes("RETRY") || upperKey.includes("TIMEOUT")) {
      return "aiRuntime";
    }
    return "aiOther";
  }, []);

  const getGroupMeta = useCallback(
    (category: string, groupId: SettingGroupId) => {
      if (category !== "ai") {
        return {
          title: t("admin.settings.groupTitles.default"),
          description: t("admin.settings.groupDescriptions.default"),
        };
      }

      switch (groupId) {
        case "aiContent":
          return {
            title: t("admin.settings.groupTitles.aiContent"),
            description: t("admin.settings.groupDescriptions.aiContent"),
          };
        case "aiCatalog":
          return {
            title: t("admin.settings.groupTitles.aiCatalog"),
            description: t("admin.settings.groupDescriptions.aiCatalog"),
          };
        case "aiTranslation":
          return {
            title: t("admin.settings.groupTitles.aiTranslation"),
            description: t("admin.settings.groupDescriptions.aiTranslation"),
          };
        case "aiRuntime":
          return {
            title: t("admin.settings.groupTitles.aiRuntime"),
            description: t("admin.settings.groupDescriptions.aiRuntime"),
          };
        case "aiOther":
          return {
            title: t("admin.settings.groupTitles.aiOther"),
            description: t("admin.settings.groupDescriptions.aiOther"),
          };
        default:
          return {
            title: t("admin.settings.groupTitles.default"),
            description: t("admin.settings.groupDescriptions.default"),
          };
      }
    },
    [t]
  );

  const fetchData = useCallback(async () => {
    setLoading(true);
    try {
      const result = await getSettings();
      setSettings(result);
      const values: Record<string, string> = {};
      result.forEach((s) => {
        values[s.key] = s.value || "";
      });
      setEditedValues(values);
    } catch (error) {
      console.error("Failed to fetch settings:", error);
      toast.error(t('admin.toast.fetchSettingsFailed'));
    } finally {
      setLoading(false);
    }
  }, [t]);

  useEffect(() => {
    fetchData();
  }, [fetchData]);

  const formatSettingLabel = useCallback((key: string) => {
    return key
      .toLowerCase()
      .split("_")
      .map((chunk) => chunk.charAt(0).toUpperCase() + chunk.slice(1))
      .join(" ");
  }, []);

  const getSettingPrefix = useCallback((key: string): string | null => {
    for (const suffix of ["_REQUEST_TYPE", "_ENDPOINT", "_API_KEY", "_MODEL"]) {
      if (key.endsWith(suffix)) {
        return key.slice(0, -suffix.length);
      }
    }
    return null;
  }, []);

  const handleFieldChange = useCallback((key: string, value: string) => {
    setEditedValues((prev) => {
      const next = {
        ...prev,
        [key]: value,
      };
      if (key.endsWith("_REQUEST_TYPE") && value === "LMStudio") {
        const prefix = key.slice(0, -"_REQUEST_TYPE".length);
        const endpointKey = `${prefix}_ENDPOINT`;
        const modelKey = `${prefix}_MODEL`;
        if (endpointKey in prev && !prev[endpointKey]?.trim()) {
          next[endpointKey] = LM_STUDIO_LOCAL_ENDPOINT;
        }
        if (
          modelKey in prev &&
          (!prev[modelKey]?.trim() || prev[modelKey]?.trim() === "gemini-3.8-flash")
        ) {
          next[modelKey] = LM_STUDIO_DEFAULT_MODEL;
        }
      }
      return next;
    });
  }, []);

  const handleTestEndpoint = useCallback(
    async (endpointKey: string, prefix: string) => {
      setTestingKey(endpointKey);
      const provider = editedValues[`${prefix}_REQUEST_TYPE`]?.trim() || "OpenAI";
      const rawEndpoint = editedValues[endpointKey]?.trim();
      const endpoint = rawEndpoint || (provider === "LMStudio" ? LM_STUDIO_LOCAL_ENDPOINT : undefined);
      try {
        const apiKey = editedValues[`${prefix}_API_KEY`]?.trim() || undefined;
        const result = await testModelConnection({
          provider,
          endpoint,
          apiKey,
        });
        setConnectionResults((prev) => ({ ...prev, [endpointKey]: result }));
        if (result.connected) {
          if (result.endpoint) {
            handleFieldChange(endpointKey, result.endpoint);
          }
          toast.success(result.message || t('admin.models.connectionSuccess', { count: result.models.length }));
        } else {
          toast.error(result.message || t('admin.models.connectionFailed'));
        }
      } catch (error) {
        const message = error instanceof Error ? error.message : t('admin.models.connectionFailed');
        setConnectionResults((prev) => ({
          ...prev,
          [endpointKey]: {
            connected: false,
            endpoint: endpoint || "",
            message,
            models: [],
          },
        }));
        toast.error(message);
      } finally {
        setTestingKey(null);
      }
    },
    [editedValues, handleFieldChange, t]
  );

  const handleSave = async () => {
    setSaving(true);
    try {
      const changedSettings = settings
        .filter((s) => editedValues[s.key] !== (s.value || ""))
        .map((s) => ({ key: s.key, value: editedValues[s.key] }));

      if (changedSettings.length === 0) {
        toast.info(t('admin.settings.noChanges'));
        setSaving(false);
        return;
      }

      await updateSettings(changedSettings);
      toast.success(t('admin.toast.saveSuccess'));
      fetchData();
    } catch {
      toast.error(t('admin.toast.saveFailed'));
    } finally {
      setSaving(false);
    }
  };

  const categories = useMemo(() => [...new Set(settings.map((s) => s.category))], [settings]);

  const settingsByCategory = useMemo(() => {
    return categories.reduce<Record<string, SystemSetting[]>>((acc, cat) => {
      acc[cat] = settings.filter((s) => s.category === cat);
      return acc;
    }, {});
  }, [categories, settings]);

  const groupedSettingsByCategory = useMemo(() => {
    return categories.reduce<Record<string, SettingGroup[]>>((acc, cat) => {
      const categorySettings = settingsByCategory[cat] ?? [];
      if (cat !== "ai") {
        acc[cat] = [{ id: "default", settings: categorySettings }];
        return acc;
      }

      const bucket: Record<SettingGroupId, SystemSetting[]> = {
        aiContent: [],
        aiCatalog: [],
        aiTranslation: [],
        aiRuntime: [],
        aiOther: [],
        default: [],
      };

      categorySettings.forEach((setting) => {
        const groupId = resolveAiGroupId(setting.key);
        bucket[groupId].push(setting);
      });

      const order: SettingGroupId[] = ["aiContent", "aiCatalog", "aiTranslation", "aiRuntime", "aiOther"];
      acc[cat] = order.filter((id) => bucket[id].length > 0).map((id) => ({ id, settings: bucket[id] }));
      return acc;
    }, {});
  }, [categories, settingsByCategory, resolveAiGroupId]);

  const activeSettings = settingsByCategory[activeCategory] ?? [];

  useEffect(() => {
    if (categories.length === 0) return;
    if (!categories.includes(activeCategory)) {
      setActiveCategory(categories[0] ?? "general");
    }
  }, [categories, activeCategory]);

  const hasChanges = settings.some((s) => editedValues[s.key] !== (s.value || ""));
  const pendingChangeCount = settings.reduce((count, setting) => {
    return count + (editedValues[setting.key] !== (setting.value || "") ? 1 : 0);
  }, 0);
  const hasSettings = settings.length > 0;

  if (loading) {
    return (
      <div className="flex h-64 items-center justify-center">
        <Loader2 className="h-8 w-8 animate-spin text-muted-foreground" />
      </div>
    );
  }

  return (
    <div className="space-y-6">
      <div className="flex items-center justify-between">
        <h1 className="text-2xl font-bold">{t('admin.settings.title')}</h1>
        <div className="flex gap-2">
          <Button variant="outline" onClick={fetchData}>
            <RefreshCw className="mr-2 h-4 w-4" />
            {t('admin.common.refresh')}
          </Button>
          <Button onClick={handleSave} disabled={saving || !hasChanges}>
            {saving ? (
              <Loader2 className="mr-2 h-4 w-4 animate-spin" />
            ) : (
              <Save className="mr-2 h-4 w-4" />
            )}
            {t('admin.settings.saveChanges')}
          </Button>
        </div>
      </div>

      {!hasSettings ? (
        <Card className="flex h-64 items-center justify-center">
          <div className="text-center">
            <Settings className="mx-auto h-12 w-12 text-muted-foreground" />
            <p className="mt-4 text-muted-foreground">{t('admin.settings.noSettings')}</p>
          </div>
        </Card>
      ) : (
        <Tabs value={activeCategory} onValueChange={setActiveCategory} className="space-y-6">
          <div className="grid gap-6 lg:grid-cols-[280px,1fr]">
            <div className="space-y-4">
              <Card className="border-primary/20 bg-gradient-to-br from-primary/10 via-background to-background p-5 text-sm">
                <p className="text-xs font-semibold uppercase tracking-wide text-primary">
                  {t('admin.settings.title')}
                </p>
                <div className="mt-4 space-y-4">
                  <div className="flex items-center gap-4">
                    <div className="rounded-full bg-primary/15 p-3 text-primary">
                      {categoryIcons[activeCategory] || <Settings className="h-6 w-6" />}
                    </div>
                    <div>
                      <p className="text-xs uppercase text-muted-foreground">{t('admin.settings.activeCategory')}</p>
                      <p className="text-lg font-semibold">
                        {categoryLabels[activeCategory] || activeCategory}
                      </p>
                      <p className="text-xs text-muted-foreground">
                        {t('admin.settings.categorySummary', {
                          settings: activeSettings.length,
                          pending: pendingChangeCount,
                        })}
                      </p>
                    </div>
                  </div>
                  <div className="grid grid-cols-2 gap-3">
                    <div className="rounded-xl border border-primary/20 bg-background/40 p-3">
                      <p className="text-[11px] uppercase tracking-wide text-muted-foreground">
                        {t('admin.settings.statCategories')}
                      </p>
                      <p className="text-xl font-semibold">{categories.length}</p>
                    </div>
                    <div className="rounded-xl border border-primary/20 bg-background/40 p-3">
                      <p className="text-[11px] uppercase tracking-wide text-muted-foreground">
                        {t('admin.settings.statFields')}
                      </p>
                      <p className="text-xl font-semibold">{settings.length}</p>
                    </div>
                  </div>
                </div>
              </Card>

              <Card className="p-4">
                <div className="mb-3 flex items-center justify-between text-xs uppercase tracking-wide text-muted-foreground">
                  <span>{t('admin.settings.categoryNavigation')}</span>
                  <span>{t('admin.settings.categoriesLabel')}</span>
                </div>
                <div className="sticky top-24 space-y-3">
                  <TabsList className="flex flex-col gap-3 bg-transparent p-0">
                    {categories.map((cat) => (
                      <TabsTrigger
                        key={cat}
                        value={cat}
                        className="flex w-full flex-col gap-1 rounded-xl border border-border/60 px-4 py-3 text-left transition hover:border-primary/50 hover:bg-primary/5 data-[state=active]:border-primary data-[state=active]:bg-primary/10"
                      >
                        <div className="flex items-center justify-between text-sm font-medium">
                          <div className="flex items-center gap-2">
                            {categoryIcons[cat] || <Settings className="h-4 w-4" />}
                            {categoryLabels[cat] || cat}
                          </div>
                          <Badge variant="secondary" className="text-[11px]">
                            {(settingsByCategory[cat]?.length ?? 0)}
                          </Badge>
                        </div>
                        <span className="text-xs text-muted-foreground">
                          {t('admin.settings.manageCategory')}
                        </span>
                      </TabsTrigger>
                    ))}
                  </TabsList>
                </div>
              </Card>
            </div>

            <div className="space-y-6">
              {categories.map((cat) => {
                const categorySettings = settingsByCategory[cat] ?? [];
                const groupedSettings = groupedSettingsByCategory[cat] ?? [{ id: "default", settings: categorySettings }];
                return (
                  <TabsContent key={cat} value={cat} className="mt-0">
                    <Card className="p-6">
                      <div className="flex flex-wrap items-center justify-between gap-3 border-b border-border/60 pb-4">
                        <div>
                          <p className="text-xs uppercase tracking-wide text-muted-foreground">
                            {t('admin.settings.categoryHeading')}
                          </p>
                          <h2 className="text-xl font-semibold">
                            {categoryLabels[cat] || cat}
                          </h2>
                        </div>
                        <div className="flex items-center gap-2">
                          <Badge variant="outline" className="text-xs uppercase tracking-wide">
                            {t('admin.settings.settingsCount', { count: categorySettings.length })}
                          </Badge>
                          {pendingChangeCount > 0 && (
                            <Badge className="text-xs">
                              {t('admin.settings.pendingCount', { count: pendingChangeCount })}
                            </Badge>
                          )}
                        </div>
                      </div>

                      <div className="mt-6 space-y-6">
                        {groupedSettings.map((group) => {
                          const groupMeta = getGroupMeta(cat, group.id);
                          return (
                            <section key={`${cat}-${group.id}`} className="space-y-3">
                              <div className="flex flex-wrap items-center justify-between gap-2">
                                <div>
                                  <h3 className="text-sm font-semibold">{groupMeta.title}</h3>
                                  <p className="text-xs text-muted-foreground">{groupMeta.description}</p>
                                </div>
                                <Badge variant="secondary" className="text-[11px] uppercase tracking-wide">
                                  {t('admin.settings.settingsCount', { count: group.settings.length })}
                                </Badge>
                              </div>

                              <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
                                {group.settings.map((setting) => {
                                  const lowerKey = setting.key.toLowerCase();
                                  const isTemplateField = (setting.value?.length || 0) > 100 || lowerKey.includes("template");
                                  const isSensitiveField =
                                    lowerKey.includes("key") ||
                                    lowerKey.includes("secret") ||
                                    lowerKey.includes("password");
                                  const isSelectField = setting.key.endsWith("_REQUEST_TYPE");
                                  const isEndpointField = setting.key.endsWith("_ENDPOINT");
                                  const isApiKeyField = setting.key.endsWith("_API_KEY");
                                  const settingPrefix = getSettingPrefix(setting.key);
                                  const isLmStudioContext =
                                    settingPrefix !== null &&
                                    editedValues[`${settingPrefix}_REQUEST_TYPE`] === "LMStudio";
                                  const currentValue = editedValues[setting.key] || "";
                                  const hasPendingChange = currentValue !== (setting.value || "");
                                  const endpointTestResult = connectionResults[setting.key];

                                  return (
                                    <div
                                      key={setting.key}
                                      className="flex flex-col gap-3 rounded-2xl border border-border/70 bg-card/50 p-4 shadow-sm backdrop-blur"
                                    >
                                      <div className="flex items-start justify-between gap-3">
                                        <div>
                                          <p className="text-sm font-semibold text-foreground">
                                            {formatSettingLabel(setting.key)}
                                          </p>
                                          <p className="text-[11px] font-mono uppercase tracking-wide text-muted-foreground">
                                            {setting.key}
                                          </p>
                                          {setting.description && (
                                            <p className="mt-1 text-xs text-muted-foreground line-clamp-2">
                                              {setting.description}
                                            </p>
                                          )}
                                        </div>
                                        {hasPendingChange && (
                                          <Badge className="shrink-0 text-[11px]">
                                            {t('admin.settings.pendingChange')}
                                          </Badge>
                                        )}
                                      </div>

                                      {isSelectField ? (
                                        <Select
                                          value={currentValue || undefined}
                                          onValueChange={(value) => handleFieldChange(setting.key, value)}
                                        >
                                          <SelectTrigger>
                                            <SelectValue placeholder={t('admin.settings.selectRequestType')} />
                                          </SelectTrigger>
                                          <SelectContent>
                                            {requestTypeOptions.map((option) => (
                                              <SelectItem key={option} value={option}>
                                                {t(`admin.settings.requestTypeOptions.${option}`)}
                                              </SelectItem>
                                            ))}
                                          </SelectContent>
                                        </Select>
                                      ) : isTemplateField ? (
                                        <Textarea
                                          value={currentValue}
                                          onChange={(e) => handleFieldChange(setting.key, e.target.value)}
                                          rows={4}
                                          className="font-mono text-sm"
                                        />
                                      ) : isSensitiveField ? (
                                        <div className="space-y-1.5">
                                          <Input
                                            type="password"
                                            value={currentValue}
                                            onChange={(e) => handleFieldChange(setting.key, e.target.value)}
                                            placeholder={
                                              isApiKeyField && isLmStudioContext
                                                ? t('admin.mcps.optional')
                                                : undefined
                                            }
                                          />
                                          {isApiKeyField && isLmStudioContext && (
                                            <p className="text-xs text-muted-foreground">
                                              {t('admin.settings.lmStudioApiKeyHelper')}
                                            </p>
                                          )}
                                        </div>
                                      ) : (
                                        <div className="space-y-2">
                                          <Input
                                            value={currentValue}
                                            onChange={(e) => handleFieldChange(setting.key, e.target.value)}
                                            placeholder={
                                              isEndpointField && isLmStudioContext
                                                ? LM_STUDIO_LOCAL_ENDPOINT
                                                : undefined
                                            }
                                          />
                                          {isEndpointField && settingPrefix && (
                                            <div className="space-y-2">
                                              {isLmStudioContext && (
                                                <p className="text-xs text-muted-foreground">
                                                  {t('admin.settings.lmStudioEndpointHelper')}
                                                </p>
                                              )}
                                              <Button
                                                type="button"
                                                variant="outline"
                                                size="sm"
                                                onClick={() => handleTestEndpoint(setting.key, settingPrefix)}
                                                disabled={testingKey === setting.key}
                                              >
                                                {testingKey === setting.key ? (
                                                  <Loader2 className="mr-2 h-3.5 w-3.5 animate-spin" />
                                                ) : (
                                                  <Plug className="mr-2 h-3.5 w-3.5" />
                                                )}
                                                {testingKey === setting.key
                                                  ? t('admin.settings.testingConnection')
                                                  : t('admin.settings.testConnection')}
                                              </Button>
                                              {endpointTestResult && (
                                                <div
                                                  className={`rounded-md border p-2.5 text-xs space-y-1.5 ${
                                                    endpointTestResult.connected
                                                      ? "border-green-500/40 bg-green-500/10 text-green-700 dark:text-green-300"
                                                      : "border-red-500/40 bg-red-500/10 text-red-700 dark:text-red-300"
                                                  }`}
                                                >
                                                  <div className="flex items-center gap-1.5 font-medium">
                                                    {endpointTestResult.connected ? (
                                                      <CheckCircle className="h-3.5 w-3.5 shrink-0" />
                                                    ) : (
                                                      <XCircle className="h-3.5 w-3.5 shrink-0" />
                                                    )}
                                                    <span>{endpointTestResult.message}</span>
                                                  </div>
                                                  {endpointTestResult.connected &&
                                                    endpointTestResult.models.length > 0 && (
                                                      <div className="space-y-1">
                                                        <p className="text-[11px] font-medium text-foreground">
                                                          {t('admin.settings.availableModels')}
                                                        </p>
                                                        <div className="flex max-h-24 flex-wrap gap-1 overflow-y-auto">
                                                          {endpointTestResult.models.map((modelId) => (
                                                            <button
                                                              key={modelId}
                                                              type="button"
                                                              onClick={() =>
                                                                handleFieldChange(`${settingPrefix}_MODEL`, modelId)
                                                              }
                                                              className={`rounded border px-1.5 py-0.5 font-mono text-[11px] transition ${
                                                                editedValues[`${settingPrefix}_MODEL`] === modelId
                                                                  ? "border-primary bg-primary text-primary-foreground"
                                                                  : "border-border bg-background text-foreground hover:border-primary"
                                                              }`}
                                                            >
                                                              {modelId}
                                                            </button>
                                                          ))}
                                                        </div>
                                                      </div>
                                                    )}
                                                </div>
                                              )}
                                            </div>
                                          )}
                                        </div>
                                      )}
                                    </div>
                                  );
                                })}
                              </div>
                            </section>
                          );
                        })}
                      </div>
                    </Card>
                  </TabsContent>
                );
              })}
            </div>
          </div>
        </Tabs>
      )}

      {hasChanges && (
        <div className="fixed bottom-6 right-6">
          <Button onClick={handleSave} disabled={saving} size="lg" className="shadow-lg">
            {saving ? (
              <Loader2 className="mr-2 h-4 w-4 animate-spin" />
            ) : (
              <Save className="mr-2 h-4 w-4" />
            )}
            {t('admin.settings.saveChanges')}
          </Button>
        </div>
      )}
    </div>
  );
}
