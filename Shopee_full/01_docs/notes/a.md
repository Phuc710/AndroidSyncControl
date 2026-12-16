(async function generateTeamFreeLink() {
  const WORKSPACE_NAME = "MyTeam";
  const SEAT_QUANTITY = 5; // Đổi thành 2 hoặc 5 tùy nhu cầu
  const COUNTRY = "VN";
  const CURRENCY = "VND";

  console.log("Đang lấy accessToken...");
  let accessToken;
  try {
    const s = await fetch("/api/auth/session").then((r) => r.json());
    accessToken = s?.accessToken;
    if (!accessToken) throw new Error("Chưa đăng nhập hoặc không tìm thấy accessToken");
  } catch (e) {
    console.error("Lấy Token thất bại:", e.message);
    return;
  }
  console.log("Lấy Token thành công!");

  const payload = {
    entry_point: "team_workspace_purchase_modal",
    plan_name: "chatgptteamplan",
    team_plan_data: {
      workspace_name: WORKSPACE_NAME,
      price_interval: "month",
      seat_quantity: SEAT_QUANTITY,
    },
    billing_details: {
      country: COUNTRY,
      currency: CURRENCY,
    },
    cancel_url: "https://chatgpt.com/#pricing",
    checkout_ui_mode: "hosted",
    promo_campaign: {
      promo_campaign_id: "team-1-month-free",
      is_coupon_from_query_param: false,
    },
  };

  console.log("Đang tạo link thanh toán Stripe...");
  try {
    const resp = await fetch("/backend-api/payments/checkout", {
      method: "POST",
      headers: {
        Authorization: `Bearer ${accessToken}`,
        "Content-Type": "application/json",
      },
      body: JSON.stringify(payload),
    });

    const data = await resp.json();
    const url = data.url || data.stripe_hosted_url || data.checkout_url;

    if (url) {
      console.log("Tạo link thành công:");
      console.log(url);
    } else {
      console.warn("Không lấy được link, phản hồi từ server:", data);
    }
  } catch (e) {
    console.error("Lỗi khi gọi API checkout:", e.message);
  }
})();