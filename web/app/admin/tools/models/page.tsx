"use client";

import React, { useEffect, useState, useCallback } from "react";
import { Card } from "@/components/ui/card";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { Switch } from "@/components/ui/switch";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
  DialogFooter,
} from "@/components/ui/dialog";
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from "@/components/ui/alert-dialog";
import {
  getModelConfigs,
  createModelConfig,
  updateModelConfig,
  deleteModelConfig,
  testModelConnection,
  ModelConfig,
  ModelConnectionTestResult,
} from "@/lib/admin-api";
import {
  Loader2,
  Trash2,
  Edit,
  RefreshCw,
  Plus,
  Bot,
  CheckCircle,
  XCircle,
  Star,
  Plug,
} from "lucide-react";
import { toast } from "sonner";
import { useTranslations } from "@/hooks/use-translations";

const LM_STUDIO_LOCAL_ENDPOINT = "http://127.0.0.1:1234/v1";
const LM_STUDIO_DOCKER_ENDPOINT = "http://host.docker.internal:1234/v1";
const LM_STUDIO_DEFAULT_MODEL = "google/gemma-4-e4b";

export default function AdminModelsPage() {
  const [configs, setConfigs] = useState<ModelConfig[]>([]);
  const [loading, setLoading] = useState(true);
  const [showDialog, setShowDialog] = useState(false);
  const [editingConfig, setEditingConfig] = useState<ModelConfig | null>(null);
  const [deleteId, setDeleteId] = useState<string | null>(null);
  const [testingConnection, setTestingConnection] = useState(false);
  const [connectionResult, setConnectionResult] = useState<ModelConnectionTestResult | null>(null);
  const [formData, setFormData] = useState({
    name: "",
    provider: "OpenAI",
    modelId: "",
    endpoint: "",
    apiKey: "",
    isDefault: false,
    isActive: true,
    description: "",
  });
  const t = useTranslations();

  const providers = [
    { value: "OpenAI", label: "OpenAI" },
    { value: "Anthropic", label: "Anthropic" },
    { value: "AzureOpenAI", label: "Azure OpenAI" },
    { value: "Google", label: "Google" },
    { value: "LMStudio", label: t('admin.models.providerLmStudio') },
    { value: "Custom", label: t('admin.models.custom') },
  ];

  const isLmStudio = formData.provider === "LMStudio";

  const getProviderLabel = (provider: string) => {
    const match = providers.find((p) => p.value.toLowerCase() === provider.toLowerCase());
    return match ? match.label : provider;
  };

  const fetchData = useCallback(async () => {
    setLoading(true);
    try {
      const result = await getModelConfigs();
      setConfigs(result);
    } catch (error) {
      console.error("Failed to fetch Model configs:", error);
      toast.error(t('admin.toast.fetchModelFailed'));
    } finally {
      setLoading(false);
    }
  }, [t]);

  useEffect(() => {
    fetchData();
  }, [fetchData]);

  const openCreateDialog = () => {
    setEditingConfig(null);
    setConnectionResult(null);
    setFormData({
      name: "",
      provider: "OpenAI",
      modelId: "",
      endpoint: "",
      apiKey: "",
      isDefault: false,
      isActive: true,
      description: "",
    });
    setShowDialog(true);
  };

  const openEditDialog = (config: ModelConfig) => {
    setEditingConfig(config);
    setConnectionResult(null);
    setFormData({
      name: config.name,
      provider: config.provider,
      modelId: config.modelId,
      endpoint: config.endpoint || "",
      apiKey: config.apiKey || "",
      isDefault: config.isDefault,
      isActive: config.isActive,
      description: config.description || "",
    });
    setShowDialog(true);
  };

  const handleProviderChange = (provider: string) => {
    setConnectionResult(null);
    setFormData((prev) => {
      if (provider === "LMStudio") {
        return {
          ...prev,
          provider,
          endpoint: prev.endpoint.trim() ? prev.endpoint : LM_STUDIO_LOCAL_ENDPOINT,
          modelId: prev.modelId.trim() ? prev.modelId : LM_STUDIO_DEFAULT_MODEL,
        };
      }
      return {
        ...prev,
        provider,
        endpoint:
          prev.endpoint === LM_STUDIO_LOCAL_ENDPOINT || prev.endpoint === LM_STUDIO_DOCKER_ENDPOINT
            ? ""
            : prev.endpoint,
        modelId: prev.modelId === LM_STUDIO_DEFAULT_MODEL ? "" : prev.modelId,
      };
    });
  };

  const handleTestConnection = async () => {
    setTestingConnection(true);
    setConnectionResult(null);
    try {
      const result = await testModelConnection({
        provider: formData.provider,
        endpoint: formData.endpoint.trim() || undefined,
        apiKey: formData.apiKey.trim() || undefined,
      });
      setConnectionResult(result);
      if (result.connected) {
        if (result.endpoint) {
          setFormData((prev) => ({ ...prev, endpoint: result.endpoint }));
        }
        toast.success(
          result.models.length > 0
            ? t('admin.models.connectionSuccess', { count: result.models.length })
            : t('admin.models.connectionSuccessNoModels')
        );
      } else {
        toast.error(result.message || t('admin.models.connectionFailed'));
      }
    } catch (error) {
      const message = error instanceof Error ? error.message : t('admin.models.connectionFailed');
      setConnectionResult({
        connected: false,
        endpoint: formData.endpoint,
        message,
        models: [],
      });
      toast.error(message);
    } finally {
      setTestingConnection(false);
    }
  };

  const handleSave = async () => {
    if (!formData.name.trim() || !formData.modelId.trim()) {
      toast.error(t('admin.toast.fillRequired'));
      return;
    }
    try {
      const payload = {
        ...formData,
        endpoint: formData.endpoint.trim() || undefined,
        apiKey:
          formData.provider === "LMStudio"
            ? formData.apiKey.trim()
            : formData.apiKey.trim() || undefined,
      };
      if (editingConfig) {
        await updateModelConfig(editingConfig.id, payload);
        toast.success(t('admin.toast.updateSuccess'));
      } else {
        await createModelConfig(payload);
        toast.success(t('admin.toast.createSuccess'));
      }
      setShowDialog(false);
      fetchData();
    } catch {
      toast.error(editingConfig ? t('admin.toast.updateFailed') : t('admin.toast.createFailed'));
    }
  };

  const handleDelete = async () => {
    if (!deleteId) return;
    try {
      await deleteModelConfig(deleteId);
      toast.success(t('admin.toast.deleteSuccess'));
      setDeleteId(null);
      fetchData();
    } catch {
      toast.error(t('admin.toast.deleteFailed'));
    }
  };

  const handleToggleActive = async (config: ModelConfig) => {
    try {
      await updateModelConfig(config.id, {
        name: config.name,
        provider: config.provider,
        modelId: config.modelId,
        endpoint: config.endpoint,
        isDefault: config.isDefault,
        isActive: !config.isActive,
        description: config.description,
      });
      toast.success(config.isActive ? t('admin.models.disabled') : t('admin.models.enabled'));
      fetchData();
    } catch {
      toast.error(t('admin.toast.operationFailed'));
    }
  };

  const handleSetDefault = async (config: ModelConfig) => {
    if (config.isDefault) return;
    try {
      await updateModelConfig(config.id, {
        name: config.name,
        provider: config.provider,
        modelId: config.modelId,
        endpoint: config.endpoint,
        isDefault: true,
        isActive: config.isActive,
        description: config.description,
      });
      toast.success(t('admin.toast.setDefaultSuccess'));
      fetchData();
    } catch {
      toast.error(t('admin.toast.operationFailed'));
    }
  };

  return (
    <div className="space-y-6">
      <div className="flex items-center justify-between">
        <h1 className="text-2xl font-bold">{t('admin.models.title')}</h1>
        <div className="flex gap-2">
          <Button variant="outline" onClick={fetchData}>
            <RefreshCw className="mr-2 h-4 w-4" />
            {t('admin.common.refresh')}
          </Button>
          <Button onClick={openCreateDialog}>
            <Plus className="mr-2 h-4 w-4" />
            {t('admin.models.createModel')}
          </Button>
        </div>
      </div>

      {/* Configuration list */}
      {loading ? (
        <div className="flex h-64 items-center justify-center">
          <Loader2 className="h-8 w-8 animate-spin text-muted-foreground" />
        </div>
      ) : configs.length === 0 ? (
        <Card className="flex h-64 items-center justify-center">
          <div className="text-center">
            <Bot className="mx-auto h-12 w-12 text-muted-foreground" />
            <p className="mt-4 text-muted-foreground">{t('admin.models.noModels')}</p>
            <Button className="mt-4" onClick={openCreateDialog}>
              <Plus className="mr-2 h-4 w-4" />
              {t('admin.models.addFirst')}
            </Button>
          </div>
        </Card>
      ) : (
        <div className="grid gap-4 md:grid-cols-2 lg:grid-cols-3">
          {configs.map((config) => (
            <Card key={config.id} className={`p-6 ${config.isDefault ? "ring-2 ring-primary" : ""}`}>
              <div className="flex items-start justify-between">
                <div className="flex items-center gap-3">
                  <div className={`rounded-full p-2 ${config.isActive ? "bg-blue-100 dark:bg-blue-900" : "bg-gray-100 dark:bg-gray-800"}`}>
                    <Bot className={`h-5 w-5 ${config.isActive ? "text-blue-600 dark:text-blue-400" : "text-gray-500"}`} />
                  </div>
                  <div>
                    <div className="flex items-center gap-2">
                      <h3 className="font-semibold">{config.name}</h3>
                      {config.isDefault && (
                        <Star className="h-4 w-4 text-yellow-500 fill-yellow-500" />
                      )}
                    </div>
                    <p className="text-xs text-muted-foreground">{getProviderLabel(config.provider)}</p>
                  </div>
                </div>
                <div className="flex gap-1">
                  <Button variant="ghost" size="icon" onClick={() => openEditDialog(config)}>
                    <Edit className="h-4 w-4" />
                  </Button>
                  <Button variant="ghost" size="icon" onClick={() => setDeleteId(config.id)}>
                    <Trash2 className="h-4 w-4 text-red-500" />
                  </Button>
                </div>
              </div>
              <div className="mt-3 space-y-1">
                <p className="text-sm font-mono bg-muted px-2 py-1 rounded inline-block">
                  {config.modelId}
                </p>
                {config.endpoint && (
                  <p className="text-xs font-mono text-muted-foreground truncate" title={config.endpoint}>
                    {config.endpoint}
                  </p>
                )}
              </div>
              {config.description && (
                <p className="mt-2 text-sm text-muted-foreground line-clamp-2">
                  {config.description}
                </p>
              )}
              <div className="mt-4 flex items-center justify-between">
                <div className="flex items-center gap-2">
                  {config.isActive ? (
                    <span className="flex items-center gap-1 text-xs text-green-600">
                      <CheckCircle className="h-3 w-3" /> {t('admin.models.enabled')}
                    </span>
                  ) : (
                    <span className="flex items-center gap-1 text-xs text-gray-400">
                      <XCircle className="h-3 w-3" /> {t('admin.models.disabled')}
                    </span>
                  )}
                </div>
                <div className="flex items-center gap-2">
                  {!config.isDefault && (
                    <Button
                      variant="ghost"
                      size="sm"
                      onClick={() => handleSetDefault(config)}
                    >
                      {t('admin.models.setDefault')}
                    </Button>
                  )}
                  <Switch
                    checked={config.isActive}
                    onCheckedChange={() => handleToggleActive(config)}
                  />
                </div>
              </div>
            </Card>
          ))}
        </div>
      )}

      {/* Create/edit dialog */}
      <Dialog open={showDialog} onOpenChange={setShowDialog}>
        <DialogContent className="max-w-lg">
          <DialogHeader>
            <DialogTitle>{editingConfig ? t('admin.models.editModel') : t('admin.models.createModel')}</DialogTitle>
          </DialogHeader>
          <div className="space-y-4">
            <div>
              <label className="text-sm font-medium">{t('admin.models.displayName')} *</label>
              <Input
                value={formData.name}
                onChange={(e) => setFormData({ ...formData, name: e.target.value })}
                placeholder={isLmStudio ? t('admin.models.lmStudioNamePlaceholder') : t('admin.models.namePlaceholder')}
              />
            </div>
            <div className="grid grid-cols-2 gap-4">
              <div>
                <label className="text-sm font-medium">{t('admin.models.provider')} *</label>
                <Select
                  value={formData.provider}
                  onValueChange={handleProviderChange}
                >
                  <SelectTrigger>
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    {providers.map((p) => (
                      <SelectItem key={p.value} value={p.value}>
                        {p.label}
                      </SelectItem>
                    ))}
                  </SelectContent>
                </Select>
              </div>
              <div>
                <label className="text-sm font-medium">{t('admin.models.modelId')} *</label>
                <Input
                  value={formData.modelId}
                  onChange={(e) => setFormData({ ...formData, modelId: e.target.value })}
                  placeholder={isLmStudio ? t('admin.models.lmStudioModelIdPlaceholder') : t('admin.models.modelIdPlaceholder')}
                />
              </div>
            </div>
            <div className="space-y-2">
              <div className="flex items-center justify-between">
                <label className="text-sm font-medium">{t('admin.models.apiEndpoint')}</label>
                {isLmStudio && (
                  <div className="flex gap-1">
                    <Button
                      type="button"
                      variant="ghost"
                      size="sm"
                      className="h-6 px-2 text-xs"
                      onClick={() => setFormData({ ...formData, endpoint: LM_STUDIO_LOCAL_ENDPOINT })}
                    >
                      {t('admin.models.useLocalEndpoint')}
                    </Button>
                    <Button
                      type="button"
                      variant="ghost"
                      size="sm"
                      className="h-6 px-2 text-xs"
                      onClick={() => setFormData({ ...formData, endpoint: LM_STUDIO_DOCKER_ENDPOINT })}
                    >
                      {t('admin.models.useDockerEndpoint')}
                    </Button>
                  </div>
                )}
              </div>
              <Input
                value={formData.endpoint}
                onChange={(e) => setFormData({ ...formData, endpoint: e.target.value })}
                placeholder={isLmStudio ? t('admin.models.lmStudioEndpointPlaceholder') : t('admin.models.endpointPlaceholder')}
              />
              {isLmStudio && (
                <p className="text-xs text-muted-foreground">
                  {t('admin.models.lmStudioEndpointHelper')}
                </p>
              )}
              {(isLmStudio || formData.provider === "OpenAI" || formData.provider === "Custom") && (
                <div className="pt-1 space-y-2">
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    onClick={handleTestConnection}
                    disabled={testingConnection}
                  >
                    {testingConnection ? (
                      <Loader2 className="mr-2 h-3.5 w-3.5 animate-spin" />
                    ) : (
                      <Plug className="mr-2 h-3.5 w-3.5" />
                    )}
                    {testingConnection ? t('admin.models.testingConnection') : t('admin.models.testConnection')}
                  </Button>

                  {connectionResult && (
                    <div
                      className={`rounded-md border p-3 text-xs space-y-2 ${
                        connectionResult.connected
                          ? "border-green-500/40 bg-green-500/10 text-green-700 dark:text-green-300"
                          : "border-red-500/40 bg-red-500/10 text-red-700 dark:text-red-300"
                      }`}
                    >
                      <div className="flex items-center gap-1.5 font-medium">
                        {connectionResult.connected ? (
                          <CheckCircle className="h-3.5 w-3.5 shrink-0" />
                        ) : (
                          <XCircle className="h-3.5 w-3.5 shrink-0" />
                        )}
                        <span>{connectionResult.message}</span>
                      </div>

                      {connectionResult.connected && connectionResult.models.length > 0 && (
                        <div className="space-y-1.5 pt-1">
                          <p className="text-[11px] font-medium text-foreground">
                            {t('admin.models.availableModels')}
                          </p>
                          <div className="flex max-h-32 flex-wrap gap-1.5 overflow-y-auto">
                            {connectionResult.models.map((modelId) => {
                              const selected = formData.modelId === modelId;
                              return (
                                <button
                                  key={modelId}
                                  type="button"
                                  onClick={() => setFormData((prev) => ({ ...prev, modelId }))}
                                  className={`rounded border px-2 py-0.5 font-mono text-[11px] transition ${
                                    selected
                                      ? "border-primary bg-primary text-primary-foreground"
                                      : "border-border bg-background text-foreground hover:border-primary"
                                  }`}
                                >
                                  {modelId}
                                </button>
                              );
                            })}
                          </div>
                        </div>
                      )}
                    </div>
                  )}
                </div>
              )}
            </div>
            <div>
              <label className="text-sm font-medium">{t('admin.models.apiKey')}</label>
              <Input
                type="password"
                value={formData.apiKey}
                onChange={(e) => setFormData({ ...formData, apiKey: e.target.value })}
                placeholder={isLmStudio ? t('admin.models.lmStudioApiKeyPlaceholder') : t('admin.mcps.optional')}
              />
              {isLmStudio && (
                <p className="mt-1 text-xs text-muted-foreground">
                  {t('admin.models.lmStudioApiKeyHelper')}
                </p>
              )}
            </div>
            <div>
              <label className="text-sm font-medium">{t('admin.models.description')}</label>
              <Textarea
                value={formData.description}
                onChange={(e) => setFormData({ ...formData, description: e.target.value })}
                placeholder={t('admin.models.modelDesc')}
                rows={2}
              />
            </div>
            <div className="flex items-center justify-between">
              <div className="flex items-center gap-2">
                <Switch
                  checked={formData.isDefault}
                  onCheckedChange={(checked) => setFormData({ ...formData, isDefault: checked })}
                />
                <label className="text-sm">{t('admin.models.setAsDefault')}</label>
              </div>
              <div className="flex items-center gap-2">
                <Switch
                  checked={formData.isActive}
                  onCheckedChange={(checked) => setFormData({ ...formData, isActive: checked })}
                />
                <label className="text-sm">{t('admin.models.enable')}</label>
              </div>
            </div>
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setShowDialog(false)}>{t('admin.common.cancel')}</Button>
            <Button onClick={handleSave}>{editingConfig ? t('admin.common.save') : t('admin.common.create')}</Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      {/* Delete confirmation dialog */}
      <AlertDialog open={!!deleteId} onOpenChange={() => setDeleteId(null)}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{t('admin.common.confirmDelete')}</AlertDialogTitle>
            <AlertDialogDescription>
              {t('admin.models.deleteWarning')}
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>{t('admin.common.cancel')}</AlertDialogCancel>
            <AlertDialogAction onClick={handleDelete} className="bg-red-600 hover:bg-red-700">
              {t('admin.common.delete')}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  );
}
