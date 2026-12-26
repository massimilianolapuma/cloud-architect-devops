{{/* Refuses files that are not the ones the generator read. */}}
{{- define "product.check" -}}
{{- if ne .Values.id .Values.expectedId }}{{ fail (printf "product: id %s in the files, %s expected" .Values.id .Values.expectedId) }}{{ end -}}
{{- if ne .Values.env .Values.expectedEnv }}{{ fail (printf "product: env %s in the files, %s expected" .Values.env .Values.expectedEnv) }}{{ end -}}
{{- if ne (toString .Values.generation) .Values.expectedGeneration }}{{ fail (printf "product: generation %v in the files, %s expected" .Values.generation .Values.expectedGeneration) }}{{ end -}}
{{- if ne .Values.release.chart .Values.expectedChart }}{{ fail "product: the release file names another chart" }}{{ end -}}
{{- if ne .Values.release.build .Chart.Version }}{{ fail (printf "product: the release file names another build, %s" .Values.release.build) }}{{ end -}}
{{- end -}}

{{/*
The product runs for an active tenant that is not in a state of a move to another hub (departing, departed,
prepared, arriving, refused). Only the two words of a tier change leave it on: a word that this chart does not know
switches it off. With productWaits the platform's part of the tenant file is not seen applied yet: no Pod and no Job
before it is, whatever else the file says.
*/}}
{{- define "product.active" -}}
{{- if and (eq .Values.lifecycle "active") (not (hasKey .Values "productWaits")) (has (.Values.move | default "") (list "" "standard-to-premium" "standard-to-premium-retire")) }}true{{ end }}
{{- end -}}

{{/* At the target of a move nothing is rendered before the tenant is accepted. At the source the workload is at zero. */}}
{{- define "product.absent" -}}{{ if has (.Values.move | default "") (list "prepared" "arriving" "refused") }}true{{ end }}{{- end -}}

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
