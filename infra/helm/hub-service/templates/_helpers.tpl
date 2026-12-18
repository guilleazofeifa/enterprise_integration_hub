{{- define "hub-service.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "hub-service.fullname" -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "hub-service.labels" -}}
app.kubernetes.io/name: {{ include "hub-service.fullname" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/part-of: enterprise-integration-hub
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version }}
{{- end -}}

{{- define "hub-service.selectorLabels" -}}
app.kubernetes.io/name: {{ include "hub-service.fullname" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{- define "hub-service.serviceAccountName" -}}
{{- if .Values.serviceAccount.create -}}
{{- default (include "hub-service.fullname" .) .Values.serviceAccount.name -}}
{{- else -}}
{{- default "default" .Values.serviceAccount.name -}}
{{- end -}}
{{- end -}}

{{- define "hub-service.image" -}}
{{- $registry := required "global.imageRegistry is required (use the acrLoginServer Bicep output)" .Values.global.imageRegistry -}}
{{- if $registry -}}
{{- printf "%s/%s:%s" $registry (required "image.repository is required" .Values.image.repository) .Values.image.tag -}}
{{- else -}}
{{- printf "%s:%s" (required "image.repository is required" .Values.image.repository) .Values.image.tag -}}
{{- end -}}
{{- end -}}
