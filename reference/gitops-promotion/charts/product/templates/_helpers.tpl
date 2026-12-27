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

{{/* The Secret with the login of the release that this chart is: db-1-8 for every build of 1.8. */}}
{{- define "product.loginSecret" -}}
{{- $v := splitList "." .Chart.Version -}}db-{{ index $v 0 }}-{{ index $v 1 }}
{{- end -}}

{{/*
How a container reaches the database: dict "root" . "as" <Secret with the login>. With a login of its own, server and
database come from the Secret of this release, also for the migration, which signs in as the owner. So neither starts before
the platform has made that login: no container of a Pod starts before all its Secrets are there.
*/}}
{{- define "product.databaseEnv" -}}
{{- $as := .as -}}
{{- with .root -}}
{{- if .Values.product.ownLogin -}}
{{- $own := include "product.loginSecret" . -}}
- name: DB_HOST
  valueFrom: {secretKeyRef: {name: {{ $own }}, key: host}}
- name: PGPORT
  valueFrom: {secretKeyRef: {name: {{ $own }}, key: port}}
- name: PGDATABASE
  valueFrom: {secretKeyRef: {name: {{ $own }}, key: dbname}}
- {name: PGSSLMODE, value: verify-full}
- {name: PGSSLROOTCERT, value: /db-ca/ca.crt}
{{- else -}}
- {name: PGHOST, value: {{ .Values.product.database.host | quote }}}
- {name: PGPORT, value: {{ .Values.product.database.port | quote }}}
- {name: PGDATABASE, value: {{ printf "tenant_%s" (.Values.id | replace "-" "_") | quote }}}
{{- end }}
- {name: PGCONNECT_TIMEOUT, value: "5"}
- name: PGUSER
  valueFrom: {secretKeyRef: {name: {{ $as }}, key: username}}
- name: PGPASSWORD
  valueFrom: {secretKeyRef: {name: {{ $as }}, key: password}}
{{- end -}}
{{- end -}}

{{/* No certificate has a name with a final dot. Without it the name is asked as it is, not first with the Pod's search list. */}}
{{- define "product.databaseHost" -}}
{{- if .Values.product.ownLogin }}export PGHOST="${DB_HOST%.}"{{ else }}:{{ end -}}
{{- end -}}
{{- define "product.databaseDns" -}}
{{- if .Values.product.ownLogin }}dnsConfig: {options: [{name: ndots, value: "1"}]}{{ end -}}
{{- end -}}
