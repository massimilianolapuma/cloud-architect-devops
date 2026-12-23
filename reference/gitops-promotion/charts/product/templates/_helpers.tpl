{{/* Refuses files that are not the ones the generator read. */}}
{{- define "product.check" -}}
{{- if ne .Values.id .Values.expectedId }}{{ fail (printf "product: id %s in the files, %s expected" .Values.id .Values.expectedId) }}{{ end -}}
{{- if ne .Values.env .Values.expectedEnv }}{{ fail (printf "product: env %s in the files, %s expected" .Values.env .Values.expectedEnv) }}{{ end -}}
{{- if ne (toString .Values.generation) .Values.expectedGeneration }}{{ fail (printf "product: generation %v in the files, %s expected" .Values.generation .Values.expectedGeneration) }}{{ end -}}
{{- if ne .Values.release.chart .Values.expectedChart }}{{ fail "product: the release file names another chart" }}{{ end -}}
{{- if ne .Values.release.build .Chart.Version }}{{ fail (printf "product: the release file names another build, %s" .Values.release.build) }}{{ end -}}
{{- end -}}

{{- define "product.active" -}}{{ if eq .Values.lifecycle "active" }}true{{ end }}{{- end -}}

{{- define "product.labels" -}}
app.kubernetes.io/part-of: product
tenant.cad/id: {{ .Values.id | quote }}
{{- end -}}

{{- define "product.image" -}}
{{ .Values.product.image.registry }}/{{ .Values.product.image.repository }}@{{ .Values.product.image.digest }}
{{- end -}}

{{- define "product.podSecurity" -}}
automountServiceAccountToken: false
enableServiceLinks: false
securityContext:
  runAsNonRoot: true
  runAsUser: 26
  runAsGroup: 26
  seccompProfile: {type: RuntimeDefault}
{{- end -}}

{{- define "product.containerSecurity" -}}
securityContext:
  allowPrivilegeEscalation: false
  readOnlyRootFilesystem: true
  capabilities: {drop: [ALL]}
{{- end -}}

{{- define "product.databaseEnv" -}}
- {name: PGHOST, value: {{ .Values.product.database.host | quote }}}
- {name: PGPORT, value: {{ .Values.product.database.port | quote }}}
- {name: PGDATABASE, value: {{ printf "tenant_%s" (.Values.id | replace "-" "_") | quote }}}
- {name: PGCONNECT_TIMEOUT, value: "5"}
- name: PGUSER
  valueFrom: {secretKeyRef: {name: db-credentials, key: username}}
- name: PGPASSWORD
  valueFrom: {secretKeyRef: {name: db-credentials, key: password}}
{{- end -}}
