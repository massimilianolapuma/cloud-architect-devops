{{/* Refuses a tenant file whose id is not the id of its file name. */}}
{{- define "tenant.check" -}}
{{- if ne .Values.id .Values.expectedId -}}
{{- fail (printf "tenant file id %q does not match its file name (%q)" .Values.id .Values.expectedId) -}}
{{- end -}}
{{- if and (eq .Values.tier "premium") (not .Values.platform.apiServer.cidr) -}}
{{- fail "platform.apiServer.cidr is required for a premium tenant" -}}
{{- end -}}
{{- end -}}

{{- define "tenant.ns" -}}tenant-{{ .Values.id }}{{- end -}}

{{/* PostgreSQL database and role: tenant_<id>, hyphens to underscores (design D4). */}}
{{- define "tenant.db" -}}tenant_{{ .Values.id | replace "-" "_" }}{{- end -}}

{{- define "tenant.purge" -}}{{ if eq .Values.lifecycle "purge" }}true{{ end }}{{- end -}}

{{- define "tenant.labels" -}}
tenant.cad/id: {{ .Values.id | quote }}
tenant.cad/tier: {{ .Values.tier | quote }}
app.kubernetes.io/part-of: tenant
{{- end -}}

{{/*
Annotations of a data-bearing object: its sync wave and, unless the tenant is being
purged, the protection marks (design D9): Argo CD neither prunes it nor deletes it
with the Application.
*/}}
{{- define "tenant.protected" -}}
argocd.argoproj.io/sync-wave: {{ .wave | quote }}
{{- if ne .root.Values.lifecycle "purge" }}
argocd.argoproj.io/sync-options: Prune=false,Delete=false
{{- end }}
{{- end -}}

{{- define "tenant.dbHost" -}}
{{- if eq .Values.tier "premium" -}}
tenant-{{ .Values.id }}-rw.tenant-{{ .Values.id }}.svc.cluster.local.
{{- else -}}
{{ .Values.platform.sharedDatabase.host }}
{{- end -}}
{{- end -}}

{{/* <namespace>/<name> of the Secret that holds the tenant role's credential. */}}
{{- define "tenant.credentialSecret" -}}
{{- if eq .Values.tier "premium" -}}
tenant-{{ .Values.id }}/tenant-{{ .Values.id }}-app
{{- else -}}
{{ .Values.platform.sharedDatabase.namespace }}/tenant-{{ .Values.id }}-db
{{- end -}}
{{- end -}}
