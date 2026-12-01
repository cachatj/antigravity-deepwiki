{{- define "antigravity-deepwiki.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "antigravity-deepwiki.fullname" -}}
{{- if .Values.fullnameOverride -}}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- $name := default .Chart.Name .Values.nameOverride -}}
{{- if contains $name .Release.Name -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{- define "antigravity-deepwiki.apiFullname" -}}
{{- printf "%s-api" (include "antigravity-deepwiki.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "antigravity-deepwiki.webFullname" -}}
{{- printf "%s-web" (include "antigravity-deepwiki.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "antigravity-deepwiki.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "antigravity-deepwiki.selectorLabels" -}}
app.kubernetes.io/name: {{ include "antigravity-deepwiki.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{- define "antigravity-deepwiki.apiSelectorLabels" -}}
{{ include "antigravity-deepwiki.selectorLabels" . }}
app.kubernetes.io/component: api
{{- end -}}

{{- define "antigravity-deepwiki.webSelectorLabels" -}}
{{ include "antigravity-deepwiki.selectorLabels" . }}
app.kubernetes.io/component: web
{{- end -}}

{{- define "antigravity-deepwiki.labels" -}}
helm.sh/chart: {{ include "antigravity-deepwiki.chart" . }}
{{ include "antigravity-deepwiki.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | trunc 63 | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{- define "antigravity-deepwiki.apiLabels" -}}
{{ include "antigravity-deepwiki.labels" . }}
app.kubernetes.io/component: api
{{- end -}}

{{- define "antigravity-deepwiki.webLabels" -}}
{{ include "antigravity-deepwiki.labels" . }}
app.kubernetes.io/component: web
{{- end -}}

{{- define "antigravity-deepwiki.serviceAccountName" -}}
{{- if .Values.serviceAccount.create -}}
{{- default (include "antigravity-deepwiki.fullname" .) .Values.serviceAccount.name -}}
{{- else -}}
{{- default "default" .Values.serviceAccount.name -}}
{{- end -}}
{{- end -}}

{{- define "antigravity-deepwiki.apiImage" -}}
{{- if .Values.api.image.digest -}}
{{- printf "%s@%s" .Values.api.image.repository .Values.api.image.digest -}}
{{- else -}}
{{- printf "%s:%s" .Values.api.image.repository (.Values.api.image.tag | default .Chart.AppVersion) -}}
{{- end -}}
{{- end -}}

{{- define "antigravity-deepwiki.webImage" -}}
{{- if .Values.web.image.digest -}}
{{- printf "%s@%s" .Values.web.image.repository .Values.web.image.digest -}}
{{- else -}}
{{- printf "%s:%s" .Values.web.image.repository (.Values.web.image.tag | default .Chart.AppVersion) -}}
{{- end -}}
{{- end -}}

{{- define "antigravity-deepwiki.claimName" -}}
{{- default (printf "%s-data" (include "antigravity-deepwiki.fullname" .) | trunc 63 | trimSuffix "-") .Values.persistence.existingClaim -}}
{{- end -}}

{{- define "antigravity-deepwiki.apiProxyUrl" -}}
{{- if .Values.web.apiProxyUrl -}}
{{- .Values.web.apiProxyUrl -}}
{{- else -}}
{{- printf "http://%s:%v" (include "antigravity-deepwiki.apiFullname" .) .Values.api.service.port -}}
{{- end -}}
{{- end -}}

{{- define "antigravity-deepwiki.hasConfig" -}}
{{- if or .Values.config .Values.lmStudio.enabled -}}true{{- end -}}
{{- end -}}

{{- define "antigravity-deepwiki.validate" -}}
{{- if and .Values.secret.existingSecret .Values.secret.values -}}
{{- fail "secret: set either existingSecret or values, not both" -}}
{{- end -}}
{{- if and .Values.httpRoute.enabled (not .Values.httpRoute.parentRefs) -}}
{{- fail "httpRoute.enabled requires at least one entry in httpRoute.parentRefs" -}}
{{- end -}}
{{- if and .Values.lmStudio.enabled (not .Values.lmStudio.endpoint) -}}
{{- fail "lmStudio.enabled requires lmStudio.endpoint to be set" -}}
{{- end -}}
{{- end -}}
