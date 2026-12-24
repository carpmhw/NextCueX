# 錯誤樣本（假資料）：每一行都應被指出

- [ ] 正常事項 | id=MD-201 | status=Todo | created=2026-12-22
- [ ] 編號重複 | id=MD-201 | status=Todo | created=2026-12-22
- [ ] 日期不存在 | id=MD-202 | status=Todo | due=2026-02-30 | created=2026-12-22
- [ ] 期限並存 | id=MD-203 | status=Todo | due=2026-12-26 | dueAt=2026-12-26T09:00+08:00 | created=2026-12-22
- [x] 勾選但未完成 | id=MD-204 | status=Todo | created=2026-12-22
- [ ] 完成但未勾選 | id=MD-205 | status=Done | completed=2026-12-21T20:15+08:00 | created=2026-12-10
- [x] 缺完成時間 | id=MD-206 | status=Done | created=2026-12-10
- [ ] 未完成卻有完成時間 | id=MD-207 | status=Todo | completed=2026-12-21T20:15+08:00 | created=2026-12-10
- [ ] 精確時間缺時差 | id=MD-208 | status=Todo | dueAt=2026-12-23T09:00 | created=2026-12-22
- [ ] 直線 | 沒跳脫 | id=MD-209 | status=Todo | created=2026-12-22
- [ ] 有空再說卻有期限 | id=MD-210 | status=Someday | due=2026-12-26 | created=2026-12-22
- [ ] 原話缺記錄日 | id=MD-211 | status=Todo | hint=下個月 | created=2026-12-22
- [ ] 沒有編號 | status=Todo | created=2026-12-22
- [ ] 狀態拼錯 | id=MD-212 | status=Doing | created=2026-12-22
隨手寫的一行字
