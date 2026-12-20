# 上流の deploy.tf への上書き (Terraform の override ファイル。ワークフローが上流の木の根に置く)。
# メールの send_email の binding を足す。属性ごと置き換わるので、上流の binding も写す
# (上流の binding が変わったらワークフローが止まる。.github/workflows/uptimeflare.yml の Render config)
resource "cloudflare_workers_script" "uptimeflare_worker" {
  bindings = [{
    name       = "REMOTE_CHECKER_DO"
    class_name = "RemoteChecker"
    type       = "durable_object_namespace"
    }, {
    name = "UPTIMEFLARE_D1"
    type = "d1"
    id   = cloudflare_d1_database.uptimeflare_d1.id
    }, {
    # 送り先は info@ だけ (uptime.config.ts の sendMail)
    name                = "SEND_EMAIL"
    type                = "send_email"
    destination_address = "info@doany.io"
  }]
}
