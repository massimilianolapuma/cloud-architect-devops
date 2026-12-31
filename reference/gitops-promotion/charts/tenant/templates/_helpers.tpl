{{- define "t.check" -}}
{{- if ne .Values.id .Values.expectedId }}{{ fail "tenant: the file's id is not the expected one" }}{{ end -}}
{{- if ne .Values.cluster .Values.expectedCluster }}{{ fail "tenant: the file's cluster is not the expected one" }}{{ end -}}
{{- end -}}
{{- define "t.ns" -}}tenant-{{ .Values.id }}{{- end -}}
{{- define "t.role" -}}tenant_{{ .Values.id | replace "-" "_" }}{{- end -}}
{{- define "t.labels" -}}
tenant.cad/id: {{ .Values.id | quote }}
cad.piece: gitops-promotion
{{- end -}}
{{/* Annotations: the wave and, for what holds data, the marks against pruning and deletion until the purge. */}}
{{- define "t.wave" -}}
argocd.argoproj.io/sync-wave: {{ .wave | quote }}
{{- if and .keep (ne .root.Values.lifecycle "purge") }}
argocd.argoproj.io/sync-options: Prune=false,Delete=false
{{- end }}
{{- end -}}
