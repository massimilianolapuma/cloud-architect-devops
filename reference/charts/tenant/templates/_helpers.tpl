{{/* Refuses a tenant file that is not the one the generator read: its id names the Application, its cluster is the destination. */}}
{{- define "tenant.check" -}}
{{- if ne .Values.id .Values.expectedId -}}
{{- fail (printf "tenant file id %q is not the id of this Application (%q)" .Values.id .Values.expectedId) -}}
{{- end -}}
{{- if ne .Values.cluster .Values.expectedCluster -}}
{{- fail (printf "tenant file cluster %q is not the destination of this Application (%q)" .Values.cluster .Values.expectedCluster) -}}
{{- end -}}
{{- if and .Values.move (ne .Values.tier "premium") (not (include "tenant.hubMove" .)) -}}
{{- fail (printf "move %q needs tier premium: only the move from standard to premium is built" .Values.move) -}}
{{- end -}}
{{- include "tenant.checkHubMove" . -}}
{{- if and (or .Values.logins .Values.loginsLeave) (eq .Values.lifecycle "active") (ne .Values.tier "standard") -}}
{{- fail "only a standard tenant has logins of its releases: `logins` and `loginsLeave` are not built for a premium one, nor for a change of tier" -}}
{{- end -}}
{{- if not .Values.platform.sharedDatabase.caSecret -}}
{{- fail "platform.sharedDatabase.caSecret is required: every Job checks who its database server is" -}}
{{- end -}}
{{- if not (hasPrefix "https://" .Values.platform.openbao.address) -}}
{{- fail "platform.openbao.address has to begin with https://: External Secrets would ignore the CA without it" -}}
{{- end -}}
{{- if not (and .Values.platform.openbao.caSecret .Values.platform.openbao.caBundle) -}}
{{- fail "platform.openbao.caSecret and caBundle are required: every Job and every SecretStore checks that OpenBao answers" -}}
{{- end -}}
{{- if and (eq .Values.tier "premium") (not .Values.platform.apiServer.cidr) -}}
{{- fail "platform.apiServer.cidr is required for a premium tenant" -}}
{{- end -}}
{{- with .Values.databaseServer -}}
{{- $own := printf "tenant-%s" $.Values.id -}}
{{- if not (or (eq . $own) (regexMatch (printf "^%s--[a-z0-9]{1,11}$" $own) .)) -}}
{{- fail (printf "databaseServer %q is not a server of this tenant: %s, or %s--<up to 11 letters and digits>" . $own $own) -}}
{{- end -}}
{{- if or (ne $.Values.tier "premium") $.Values.move -}}
{{- fail "databaseServer needs a premium tenant whose tier is not changing: a standard tenant is on the shared server" -}}
{{- end -}}
{{- end -}}
{{- if and .Values.platform.backup.objectStore (not .Values.platform.backup.storeNamespace) -}}
{{- fail "platform.backup.objectStore needs platform.backup.storeNamespace: the server could not reach its store" -}}
{{- end -}}
{{- end -}}

{{/*
Move of the tenant to another hub (design of provider-migration). `move` has the state: departing and
departed at the hub that it leaves; prepared, arriving and refused at the other one. After the acceptance
there is no state, and `arrivalChart` stays. `rehearsal` is a field of its own, because the target
rehearses while the tenant is arriving.
  hubMove   the state in the file, also at a purge
  moveState the same, empty at a purge: a purge is always the ordinary one
*/}}
{{- define "tenant.hubMove" -}}{{ if has .Values.move (list "departing" "departed" "prepared" "arriving" "refused") }}{{ .Values.move }}{{ end }}{{- end -}}
{{- define "tenant.moveState" -}}{{ if ne .Values.lifecycle "purge" }}{{ include "tenant.hubMove" . }}{{ end }}{{- end -}}

{{/*
What a move needs in the file. A file that closes a tenant always renders: with `lifecycle: suspended` a
missing field leaves out the Job that needs it, and nothing fails, because a render that fails would leave
the product running. `rehearsal` never fails: where it does not belong it is ignored.
*/}}
{{- define "tenant.checkHubMove" -}}
{{- $move := include "tenant.hubMove" . -}}
{{- $v := .Values -}}
{{- if and $move (ne $v.tier "standard") -}}
{{- fail "only a standard tenant moves to another hub: the move of a premium tenant is not built" -}}
{{- end -}}
{{- if and (eq $v.lifecycle "purge") (has $move (list "departing" "prepared" "arriving")) -}}
{{- fail "no purge while the tenant is departing, prepared or arriving: the move ends first" -}}
{{- end -}}
{{- if eq $v.lifecycle "active" -}}
{{- if and (eq $move "departing") (not $v.stop) -}}
{{- fail "`move: departing` needs `stop`, the number of this stop" -}}
{{- end -}}
{{- if and (eq $move "departing") (not $v.arrival) -}}
{{- fail "`move: departing` needs `arrival`: generation and public key out of the target's signed record" -}}
{{- end -}}
{{- if and $v.oldCopy (eq $move "prepared") (not $v.stop) -}}
{{- fail "`oldCopy` needs `stop`, the number of the last stop here: its entry in OpenBao goes with the old copy" -}}
{{- end -}}
{{- if and (eq $move "arriving") (not $v.arrivalChart) -}}
{{- fail "`move: arriving` needs `arrivalChart`, the digest of the product chart that the tenant runs at the source" -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{/* A number of the file as text: Helm reads numbers as floats, and writes nine digits as 1.23e+08. */}}
{{- define "tenant.int" -}}{{ int64 . }}{{- end -}}

{{/*
The two halves of a rehearsal.
  source: a tenant that is active and in no move. Its Job is an Application of its own, `tenant-<id>--rehearsal`
          (reference/gitops/rehearsals.yaml), because a sync waits for its Jobs and would hold back a suspension.
  target: a tenant that is arriving. The run `in` loads into the empty database and empties it again.
*/}}
{{- define "tenant.rehearsalSource" -}}
{{- if and .Values.rehearsal .Values.arrival (eq .Values.lifecycle "active") (not .Values.move) (eq .Values.tier "standard") }}true{{ end }}
{{- end -}}
{{- define "tenant.onlyRehearsal" -}}{{ if eq .Values.platform.part "rehearsal" }}true{{ end }}{{- end -}}

{{/*
What the source made and the target loads: a map with result, generation and stop, or nothing. `copied`, of
a stop, goes before `rehearsal`: both load into the same database. Incomplete is the same as absent.
*/}}
{{- define "tenant.incoming" -}}
{{- if and (eq (include "tenant.moveState" .) "arriving") .Values.arrivalChart -}}
{{- $r := .Values.rehearsal | default dict -}}
{{- if .Values.copied -}}
{{- dict "kind" "stop" "result" .Values.copied.result "generation" .Values.copied.generation "stop" .Values.copied.stop | toJson -}}
{{- else if and $r.result $r.generation -}}
{{- dict "kind" "rehearsal" "result" $r.result "generation" $r.generation "stop" $r.stop | toJson -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{/*
The certificate that a Job checks its database server with, never the CA's private key. Every Job that
connects has it: without it an impostor could answer "this database does not exist" before the sign-in.
Two servers can be in play, each with a CA of its own: the shared one, whose certificate the platform keeps
in a Secret of the provisioning namespace, and a premium tenant's, which templates/premium-ca.yaml copies there.
  ownCaSecret  the Secret with the CA of the server that holds the tenant's data
*/}}
{{- define "tenant.ownCaSecret" -}}
{{- if eq .Values.tier "premium" }}ca-{{ include "tenant.server" . }}{{ else }}{{ .Values.platform.sharedDatabase.caSecret }}{{ end }}
{{- end -}}
{{- define "tenant.caMount" -}}- {name: {{ . }}, mountPath: /{{ . }}, readOnly: true}{{- end -}}
{{- define "tenant.caVolume" -}}- {name: {{ .name }}, secret: {secretName: {{ .secret }}, items: [{key: ca.crt, path: ca.crt}]}}{{- end -}}

{{/*
A return: the tenant left this hub earlier, and its old copy is still here. Until the service has seen that gone,
and has taken `oldCopy` out of the file, this chart does for the database and the credential what a purge does, and
nothing else: no pair, no account, no namespace. The Transit key stays (`--keep-key`), because the key of the id is
the one that the pair is made beside. The same if the return is refused before the old copy is gone: without these
objects Argo CD would prune them, and the database could stay behind with nobody to name it. And the same for any
refused arrival that had a database, which then has `arrivalChart` in its file (D5d).
  removes   the database and the credential go: a purge, or the old copy
*/}}
{{- define "tenant.oldCopy" -}}{{ if and .Values.oldCopy (include "tenant.absent" .) }}true{{ end }}{{- end -}}
{{- define "tenant.removes" -}}{{ if or (include "tenant.purge" .) (include "tenant.oldCopy" .) }}true{{ end }}{{- end -}}

{{/* The states in which the account of the move exists: departing, arriving (also only prepared), rehearsal. */}}
{{- define "tenant.moveAccount" -}}
{{- if include "tenant.oldCopy" . }}
{{- else if or (has (include "tenant.moveState" .) (list "departing" "prepared" "arriving")) (include "tenant.rehearsalSource" .) }}true{{ end }}
{{- end -}}

{{/*
Nothing of the tenant exists here: an arrival that is only prepared, or was refused before it was more, and has
no `arrivalChart` in the file. Or nothing is to exist: a refused arrival whose database is being removed.
*/}}
{{- define "tenant.absent" -}}
{{- $state := include "tenant.moveState" . -}}
{{- if or (eq $state "prepared") (and (eq $state "refused") (or (not .Values.arrivalChart) .Values.oldCopy)) }}true{{ end }}
{{- end -}}

{{/*
The folder with the files of a move: one claim for each run, move-<id>--<run>-<number>, and beside it the Pod
carry-<id>--<run>-<number>, through which the persons of the move read and write it. `accepting` keeps the
claim, without that Pod, until the acceptance has been reported.
*/}}
{{- define "tenant.moveClaim" -}}
{{- $from := include "tenant.incoming" . | default "{}" | fromJson -}}
{{- if include "tenant.onlyRehearsal" . -}}
{{- if include "tenant.rehearsalSource" . }}move-{{ .Values.id }}--rehearsal-{{ include "tenant.int" .Values.rehearsal.stop }}{{ end -}}
{{- else if and (eq (include "tenant.moveState" .) "departing") .Values.stop .Values.arrival -}}
move-{{ .Values.id }}--out-{{ include "tenant.int" .Values.stop }}
{{- else if $from -}}
move-{{ .Values.id }}--{{ if eq $from.kind "rehearsal" }}rehearsal-{{ end }}in-{{ include "tenant.int" $from.stop }}
{{- else if include "tenant.accepting" . -}}
move-{{ .Values.id }}--in-{{ include "tenant.int" .Values.copied.stop }}
{{- end -}}
{{- end -}}
{{- define "tenant.accepting" -}}
{{- if and .Values.accepting .Values.arrivalChart .Values.copied (not .Values.move) (ne .Values.lifecycle "purge") (not (include "tenant.onlyRehearsal" .)) }}true{{ end }}
{{- end -}}
{{- define "tenant.folderVolume" -}}- {name: move, persistentVolumeClaim: {claimName: {{ .claim }}{{ if .readOnly }}, readOnly: true{{ end }}}}{{- end -}}
{{- define "tenant.folderMount" -}}- {name: move, mountPath: /move{{ if . }}, readOnly: true{{ end }}}{{- end -}}
{{/* The claim may be of one node: be where `carry` is, while it is there. */}}
{{- define "tenant.besideCarry" -}}
affinity:
  podAffinity:
    preferredDuringSchedulingIgnoredDuringExecution:
      - weight: 100
        podAffinityTerm:
          topologyKey: kubernetes.io/hostname
          labelSelector:
            matchLabels: {tenant.cad/claim: {{ . }}}
{{- end -}}

{{/* The product may run: its credential is delivered only then. */}}
{{- define "tenant.open" -}}{{ if and (eq .Values.lifecycle "active") (not (include "tenant.moveState" .)) }}true{{ end }}{{- end -}}

{{/*
The tenant has one login, which the Jobs use too. From `active` to `departing` nothing of the role may
change: the operator would set the old password again (CloudNativePG applies a role when its specification
changes). `departed` and `refused` close it.
*/}}
{{- define "tenant.login" -}}
{{- if or (include "tenant.moveAccount" .) (include "tenant.oldCopy" .) }}true
{{- else if include "tenant.moveState" . }}false
{{- else }}{{ ne .Values.lifecycle "suspended" }}
{{- end -}}
{{- end -}}

{{/*
Provisioning Job without a login to the database: it deletes what a refused arrival left in OpenBao. After an
acceptance the ordinary provisioning Job does it, before the product's wave; for a tenant that was accepted
while it was closed, at its first resume.
*/}}
{{- define "tenant.endMove" -}}{{ if and (eq (include "tenant.moveState" .) "refused") (not (include "tenant.oldCopy" .)) }}true{{ end }}{{- end -}}

{{- define "tenant.ns" -}}tenant-{{ .Values.id }}{{- end -}}

{{/* PostgreSQL database and role: tenant_<id>, hyphens to underscores (design D4). */}}
{{- define "tenant.db" -}}tenant_{{ .Values.id | replace "-" "_" }}{{- end -}}

{{/*
The premium tenant's CloudNativePG cluster: tenant-<id>, or the one that a recovery made and the tenant
file names in `databaseServer` (tenant-<id>--<incident>, reference/tenant-recovery).
*/}}
{{- define "tenant.server" -}}{{ .Values.databaseServer | default (printf "tenant-%s" .Values.id) }}{{- end -}}
{{- define "tenant.recovered" -}}{{ if ne (include "tenant.server" .) (printf "tenant-%s" .Values.id) }}true{{ end }}{{- end -}}

{{- define "tenant.purge" -}}{{ if eq .Values.lifecycle "purge" }}true{{ end }}{{- end -}}

{{/*
Tier change from standard to premium (design D10), driven by tenant-manager as commits:
  move: standard-to-premium         copy: the source is kept and protected, its writes are
                                    frozen, the tenant's own cluster imports the database,
                                    the provisioning Job verifies the copy and switches the
                                    credential in OpenBao;
  move: standard-to-premium-retire  retire: the source loses its marks and is dropped;
  no move                           the source objects are no longer rendered and are pruned.
*/}}
{{- define "tenant.copy" -}}{{ if eq (.Values.move | default "") "standard-to-premium" }}true{{ end }}{{- end -}}
{{- define "tenant.retire" -}}{{ if eq (.Values.move | default "") "standard-to-premium-retire" }}true{{ end }}{{- end -}}
{{- define "tenant.hasSource" -}}{{ if or (include "tenant.copy" .) (include "tenant.retire" .) }}true{{ end }}{{- end -}}

{{- define "tenant.labels" -}}
tenant.cad/id: {{ .Values.id | quote }}
tenant.cad/tier: {{ .Values.tier | quote }}
app.kubernetes.io/part-of: tenant
{{- end -}}

{{/*
Annotations of a data-bearing object: its sync wave and, unless the tenant is being
purged or the object is the source of a finished tier change (`drop`), the protection
marks (design D9): Argo CD neither prunes it nor deletes it with the Application.
*/}}
{{- define "tenant.protected" -}}
argocd.argoproj.io/sync-wave: {{ .wave | quote }}
{{- if not (or (include "tenant.removes" .root) .drop) }}
argocd.argoproj.io/sync-options: Prune=false,Delete=false
{{- end }}
{{- end -}}

{{/*
The same for default-deny, the quota and the limits: they outlive the tenant's Application, because the
product's (`tenant-<id>--product`) can end later than this one, after a tenant file was lost for example. A state
that does not name them keeps them, and is not OutOfSync by that. At a purge the namespace takes them along.
*/}}
{{- define "tenant.guardrail" -}}
{{ include "tenant.protected" (dict "root" . "wave" 0) }}
{{- if not (include "tenant.removes" .) }}
argocd.argoproj.io/compare-options: IgnoreExtraneous
{{- end }}
{{- end -}}

{{/* The account and the rights of templates/product-access.yaml: always marked, also at a purge. */}}
{{- define "tenant.outlives" -}}
argocd.argoproj.io/sync-wave: "-1"
argocd.argoproj.io/sync-options: Prune=false,Delete=false
argocd.argoproj.io/compare-options: IgnoreExtraneous
{{- end -}}

{{- define "tenant.dbHost" -}}
{{- if eq .Values.tier "premium" -}}
{{ include "tenant.server" . }}-rw.tenant-{{ .Values.id }}.svc.cluster.local.
{{- else -}}
{{ .Values.platform.sharedDatabase.host }}
{{- end -}}
{{- end -}}

{{/*
The logins of the releases (ADR 0014), of a standard tenant: who may log in as the application. `logins` has release
numbers, and `owner` for a tenant that still works as the owner of its database; no list is the same as `owner` alone.
`loginsLeave` has what leaves: it is rendered in every state, without marks, until a file no longer names it. The service
writes that file only when a provisioning Job has seen that the login has no rights: PostgreSQL drops no other, and Argo CD
would wait for it, with a suspension behind it (trial 1 g of the design).
  loginLists     the two lists, a name that is in both in the first only; without any list, both empty
  listsDigest    the label tenant.cad/logins: tenant-manager computes the same, over the names sorted by byte
  loginsRequest  the label tenant.cad/logins-request of the Jobs: the change that the lists are from, as the file has it
  loginWord      in the name of the Jobs: the list, because it is in their arguments, in the order of the file, with those
                 that leave where the arguments have them too; and the change that it is from. A list that failed may be taken
                 back to the one before it, whose Job has run. Argo CD prunes that Job as it makes the next one; one that is still there
                 would, under the same name, vouch for what it never saw. File 2 is of the same change: no new Job.
                 A restored file may lack the change. It renders without the word, or nobody could close the tenant
  loginArgument  `--logins`: at a purge, and in the run `out`, also those that leave, whose sessions have to end
A file that closes a tenant always renders: with another tier the fields are left out (tenant.check refuses an active one).
*/}}
{{- define "tenant.loginLists" -}}
{{- $in := .Values.logins | default list -}}
{{- $out := .Values.loginsLeave | default list -}}
{{- if ne .Values.tier "standard" -}}{{- $in = list -}}{{- $out = list -}}{{- end -}}
{{- if and $out (not $in) -}}{{- $in = list "owner" -}}{{- end -}}
{{- $leave := list -}}
{{- range $out -}}{{- if not (has . $in) -}}{{- $leave = append $leave . -}}{{- end -}}{{- end -}}
{{- dict "stay" $in "leave" $leave | toJson -}}
{{- end -}}
{{- define "tenant.listsDigest" -}}
{{- if and .Values.logins (eq .Values.tier "standard") }}{{ .Values.logins | sortAlpha | join "," | sha256sum | trunc 8 }}{{ end -}}
{{- end -}}
{{- define "tenant.loginsRequest" -}}
{{- if and .Values.loginsRequest (eq .Values.tier "standard") }}{{ .Values.loginsRequest }}{{ end -}}
{{- end -}}
{{- define "tenant.loginWord" -}}
{{- $lists := include "tenant.loginLists" . | fromJson -}}
{{- if $lists.stay }}/logins-{{ join "," $lists.stay }}{{ if and $lists.leave (include "tenant.removes" .) }}/leave-{{ join "," $lists.leave }}{{ end }}{{ with include "tenant.loginsRequest" . }}/request-{{ . }}{{ end }}{{ end -}}
{{- end -}}
{{- define "tenant.loginArgument" -}}
{{- $lists := include "tenant.loginLists" .root | fromJson -}}
{{- if $lists.stay }}{{ join "," (ternary (concat $lists.stay $lists.leave) $lists.stay .all) }}{{ end -}}
{{- end -}}
{{/* Of one release, `1.8`: the PostgreSQL role, and the object in the namespace of the shared server. An id has no two hyphens in a row, so neither can be another tenant's. */}}
{{- define "tenant.loginRole" -}}{{ include "tenant.db" .root }}__r_{{ .release | replace "." "_" }}{{- end -}}
{{- define "tenant.loginName" -}}tenant-{{ .root.Values.id }}--r-{{ .release | replace "." "-" }}{{- end -}}

{{/*
The Secret with the password of the owner's role on the shared server. It changes once in a tenant's life: when `owner`
leaves the list, the role takes the second one, and the first goes with the file after that, so nobody has the old
password any more.
*/}}
{{- define "tenant.ownerSecret" -}}
{{- $lists := include "tenant.loginLists" . | fromJson -}}
tenant-{{ .Values.id }}-{{ if and $lists.stay (not (has "owner" $lists.stay)) }}-owner-db{{ else }}db{{ end }}
{{- end -}}

{{/*
A password for a role on the shared server, and the Secret that holds it: generated once by External Secrets' Password
generator and never rewritten (refreshPolicy CreatedOnce + immutable target).
  name  of the generator, the ExternalSecret and the Secret     user  the role     drop  without the protection marks
*/}}
{{- define "tenant.passwordPair" -}}
{{- $data := .root.Values.platform.sharedDatabase.namespace -}}
apiVersion: generators.external-secrets.io/v1alpha1
kind: Password
metadata:
  name: {{ .name }}
  namespace: {{ $data }}
  labels:
    {{- include "tenant.labels" .root | nindent 4 }}
  annotations:
    {{- include "tenant.protected" (dict "root" .root "wave" 1 "drop" .drop) | nindent 4 }}
spec:
  length: 32
  digits: 8
  symbols: 0
  noUpper: false
  allowRepeat: true
---
apiVersion: external-secrets.io/v1
kind: ExternalSecret
metadata:
  name: {{ .name }}
  namespace: {{ $data }}
  labels:
    {{- include "tenant.labels" .root | nindent 4 }}
  annotations:
    {{- include "tenant.protected" (dict "root" .root "wave" 1 "drop" .drop) | nindent 4 }}
spec:
  refreshPolicy: CreatedOnce
  target:
    name: {{ .name }}
    creationPolicy: Owner
    immutable: true
    template:
      type: kubernetes.io/basic-auth
      metadata:
        labels:
          cnpg.io/reload: "true"
          tenant.cad/id: {{ .root.Values.id | quote }}
      data:
        username: {{ .user }}
        password: "{{ `{{ .password }}` }}"
  dataFrom:
    - sourceRef:
        generatorRef:
          apiVersion: generators.external-secrets.io/v1alpha1
          kind: Password
          name: {{ .name }}
{{- end -}}

{{/* <namespace>/<name> of the Secret that holds the tenant role's credential. */}}
{{- define "tenant.credentialSecret" -}}
{{- if eq .Values.tier "premium" -}}
tenant-{{ .Values.id }}/{{ include "tenant.server" . }}-app
{{- else -}}
{{ .Values.platform.sharedDatabase.namespace }}/{{ include "tenant.ownerSecret" . }}
{{- end -}}
{{- end -}}


{{/*
Eight hex digits of the tenant file's state (generation, tier, lifecycle, move, the server when a
recovery made it, and the logins of the releases where there is a list): the Jobs are
named after it, so each new state gets a new Job and the Job of the old state is pruned.
During a move to another hub the lifecycle is left out: a suspension ordered during the stop must not start
the provisioning Job again, which would find the password changed. A new stop is a new state.
A change of this chart is not in it by itself. A Job's Pod template cannot change, so a chart that renders another
one for the same state makes the sync of every living tenant fail: such a change needs a new word in here (`/ca`
came with the CA of the database, `/bao-ca` with that of OpenBao). A living platform of an earlier bootstrap has no way over (reference/gitops/bootstrap/README.md).
*/}}
{{- define "tenant.stateDigest" -}}
{{- $server := ternary (printf "/%s" (include "tenant.server" .)) "" (eq (include "tenant.recovered" .) "true") -}}
{{- $moving := include "tenant.moveState" . -}}
{{- $life := ternary "moving" .Values.lifecycle (ne $moving "") -}}
{{- $accepted := and .Values.arrivalChart .Values.copied (not .Values.move) -}}
{{- $step := printf "/ca/bao-ca%s%s" (ternary (printf "/stop-%s" (include "tenant.int" (.Values.stop | default 0))) "" (not (empty .Values.stop))) (ternary (printf "/accepted-%s" (dig "result" "" (.Values.copied | default dict))) "" (not (empty $accepted))) -}}
{{- if include "tenant.accepting" . }}{{ $step = printf "%s/accepting" $step }}{{ end -}}
{{- if include "tenant.oldCopy" . }}{{ $step = printf "%s/old-copy" $step }}{{ end -}}
{{- $step = printf "%s%s" $step (include "tenant.loginWord" .) -}}
{{- printf "%s/%s/%s/%s%s%s" (include "tenant.int" .Values.generation) .Values.tier $life (.Values.move | default "none") $server $step | sha256sum | trunc 8 -}}
{{- end -}}

{{/* What the provisioning Jobs were rendered from; tenant-manager compares them with the registry. */}}
{{- define "tenant.jobLabels" -}}
tenant.cad/generation: {{ include "tenant.int" .Values.generation | quote }}
tenant.cad/lifecycle: {{ .Values.lifecycle | quote }}
tenant.cad/move: {{ .Values.move | default "none" | quote }}
{{- with .Values.stop }}
tenant.cad/stop: {{ include "tenant.int" . | quote }}
{{- end }}
{{- with include "tenant.listsDigest" . }}
tenant.cad/logins: {{ . | quote }}
{{- end }}
{{- with include "tenant.loginsRequest" . }}
tenant.cad/logins-request: {{ . | quote }}
{{- end }}
{{- end -}}

{{/*
Pod template of a Job that touches only the tenant's database on the shared cluster, with the
tenant role's own credential: `freeze` (tier change) and `end-sessions` (purge, retire phase).
*/}}
{{- define "tenant.databaseJob" -}}
{{- $v := .root.Values -}}
{{- $prov := $v.platform.provisioning -}}
template:
  metadata:
    labels:
      {{- include "tenant.labels" .root | nindent 6 }}
      app.kubernetes.io/name: tenant-provisioner
  spec:
    serviceAccountName: {{ $prov.serviceAccount }}
    restartPolicy: Never
    securityContext:
      runAsNonRoot: true
      seccompProfile: {type: RuntimeDefault}
    containers:
      - name: {{ .mode }}
        image: {{ $prov.image }}
        imagePullPolicy: Never
        args:
          - --mode
          - {{ .mode }}
          - --tenant
          - {{ $v.id | quote }}
          - --credential-secret
          - {{ $v.platform.sharedDatabase.namespace }}/{{ include "tenant.ownerSecret" .root }}
          - --db-host
          - {{ $v.platform.sharedDatabase.host }}
          - --db-name
          - {{ include "tenant.db" .root }}
          - --db-ca-file
          - /db-ca/ca.crt
          {{- with include "tenant.loginArgument" (dict "root" .root "all" true) }}
          - --logins
          - {{ . | quote }}
          {{- end }}
        resources:
          {{- toYaml $prov.resources | nindent 10 }}
        securityContext:
          allowPrivilegeEscalation: false
          readOnlyRootFilesystem: true
          capabilities: {drop: [ALL]}
        volumeMounts:
          - {name: tmp, mountPath: /tmp}
          {{- include "tenant.caMount" "db-ca" | nindent 10 }}
    volumes:
      - {name: tmp, emptyDir: {sizeLimit: 16Mi}}
      {{- include "tenant.caVolume" (dict "name" "db-ca" "secret" $v.platform.sharedDatabase.caSecret) | nindent 6 }}
{{- end -}}
