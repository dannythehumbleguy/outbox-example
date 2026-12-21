variable "ORDERS_IMAGE" {}
variable "PAYMENT_IMAGE" {}

group "default" {
  targets = ["orders", "payment"]
}

target "orders" {
  context    = "../src/OrderService"
  dockerfile = "OrderService.Api/Dockerfile"
  platforms  = ["linux/arm64"]
  tags       = [ORDERS_IMAGE]
}

target "payment" {
  context    = "../src/PaymentService"
  dockerfile = "PaymentService.Api/Dockerfile"
  platforms  = ["linux/arm64"]
  tags       = [PAYMENT_IMAGE]
}
