---
"tempo": patch
---
Fix the infrastructure deployment that failed after the Flex Consumption apps merged: the backup identity's access condition named two blob actions (`deleteBlobVersion` and `permanentDelete`) that its role, Storage Blob Data Contributor, does not grant, and Azure rejects such a condition. The condition now denies only read and delete, which still means the backup identity can add backups but never read or remove one; the 365-day immutability policy blocks every other removal. CI now fails if that condition names an action the role lacks. No action needed: the deployment runs again on merge and asks for the usual approvals.
